using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Models.Common;
using CopilotBridge.Cli.Pipeline.Routing;
using CopilotBridge.Cli.Pipeline.Strategies.Codex;
using Xunit;

namespace CopilotBridge.UnitTests.Invariant;

/// <summary>
/// T2 request-build coverage — drives <see cref="ResponsesRequestBuilder.Build"/>
/// directly (internal, visible via <c>InternalsVisibleTo("copilot-unittests")</c>)
/// against the real shipping <see cref="CodexModelProfileCatalog"/>, asserting the
/// EXACT bytes it emits for the probe-derived coercions the A-suite leaves
/// untested:
/// <list type="bullet">
///   <item>per-model <c>reasoning.effort</c> fallback (<c>CoerceEffort</c> →
///         profile <c>DefaultEffort</c> for an unaccepted inbound effort);</item>
///   <item>tool drops in <c>WriteToolsWithDrops</c> (uniform
///         <c>image_generation</c> drop and profile-driven <c>custom</c> support);</item>
///   <item><c>max_output_tokens</c> round-trip (P2's fix);</item>
///   <item><c>service_tier</c> strip and <c>store</c>-only-when-true strip.</item>
/// </list>
/// The IR <see cref="MessagesRequest"/>s are built in-memory (no fixture needed):
/// each carries the minimal <c>OutputConfig.Effort</c> /
/// <c>ProviderExtensions["openai"]</c> bag that exercises one coercion, so the
/// emitted wire value is unambiguous.
/// </summary>
public class CodexRequestBuildTests
{
    // The production catalog (not a hand-built stub) so these assert the real
    // shipping profiles: large = gpt-5.3-codex (none/low/medium/high/xhigh),
    // small = MAI 1.1 Flash (minimal/low/medium/high).
    private static readonly CodexModelProfileCatalog Catalog = new();

    private static JsonObject Emit(MessagesRequest ir) =>
        JsonNode.Parse(ResponsesRequestBuilder.Build(ir, Catalog).Body)!.AsObject();

    /// <summary>Minimal IR carrying just the knobs under test (one user text turn).</summary>
    private static MessagesRequest Ir(string model, string? effort = null, JsonElement? bag = null, int maxTokens = 0)
    {
        ProviderExtensions? ext = bag is { } b
            ? new ProviderExtensions { ByProvider = new Dictionary<string, JsonElement> { ["openai"] = b } }
            : null;
        return new MessagesRequest
        {
            Model = model,
            MaxTokens = maxTokens,
            Messages = [new MessageParam { Role = Role.User, Content = [new TextBlockParam { Text = "hi" }] }],
            OutputConfig = effort is null ? null : new OutputConfig { Effort = effort },
            ProviderExtensions = ext,
        };
    }

    /// <summary>Parse a JSON literal into a detached <see cref="JsonElement"/> for the openai bag.</summary>
    private static JsonElement Bag(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Live backend contract: minimal is accepted alone on the two small
    /// profiles, but rejected when web_search is in Responses tools[]. Keep
    /// search available by raising only that combination to low.
    /// </summary>
    [Theory]
    [InlineData("mai-code-1.1-flash", "web_search", "minimal", "low")]
    [InlineData("mai-code-1.1-flash", "function", "minimal", "minimal")]
    [InlineData("mai-code-1.1-flash", "web_search", "high", "high")]
    [InlineData("mai-code-2-flash", "web_search", "minimal", "low")]
    [InlineData("mai-code-2-flash", "function", "minimal", "minimal")]
    [InlineData("mai-code-2-flash", "web_search", "max", "max")]
    [InlineData("gpt-5.3-codex", "web_search", "minimal", "xhigh")]
    public void MinimalWithWebSearch_UsesLowOnlyForRejectedCombination(
        string model, string toolType, string inboundEffort, string expectedEffort)
    {
        var bag = Bag($$"""{"tools":[{"type":"{{toolType}}","name":"probe"}]}""");
        var emitted = Emit(Ir(model, inboundEffort, bag));

        Assert.Equal(expectedEffort, emitted["reasoning"]?["effort"]?.GetValue<string>());
        Assert.Equal(toolType, emitted["tools"]?[0]?["type"]?.GetValue<string>());
    }

    [Fact]
    public void MinimalWithoutTools_RemainsMinimalOnMai11Flash()
    {
        var emitted = Emit(Ir("mai-code-1.1-flash", "minimal"));
        Assert.Equal("minimal", emitted["reasoning"]?["effort"]?.GetValue<string>());
    }

    [Fact]
    public void MinimalWithSearch_ExactModelWithoutRejectionFact_IsPreserved()
    {
        var profiles = new CodexModelProfileCatalog([
            new CodexModelProfile
            {
                CanonicalId = "future-search-friendly",
                AcceptedEfforts = ["minimal", "low", "high"],
                DefaultEffort = "high",
                RejectsMinimalWithWebSearch = false,
            },
        ]);
        var bag = Bag("""{"tools":[{"type":"web_search"}]}""");
        var wire = JsonNode.Parse(ResponsesRequestBuilder.Build(
            Ir("future-search-friendly", "minimal", bag), profiles).Body)!.AsObject();

        Assert.Equal("minimal", wire["reasoning"]?["effort"]?.GetValue<string>());
        Assert.Equal("web_search", wire["tools"]?[0]?["type"]?.GetValue<string>());
    }

    [Fact]
    public void MinimalWithSearch_UnknownNearbyModel_DoesNotBorrowSilentDowngrade()
    {
        const string requested = "mai-code-1.2-flash";
        Assert.Null(Catalog.Get(requested));
        Assert.NotNull(Catalog.GetNearest(requested, out var matched, out _));
        Assert.Equal("mai-code-1.1-flash", matched);
        var bag = Bag("""{"tools":[{"type":"web_search"}]}""");
        var wire = Emit(Ir(requested, "minimal", bag));

        Assert.Equal(requested, wire["model"]?.GetValue<string>());
        Assert.Equal("minimal", wire["reasoning"]?["effort"]?.GetValue<string>());
    }

    // ── CoerceEffort: per-model DefaultEffort fallback, read back off the wire ────
    // Contract (change #2, docs/gpt55-runaway-diagnosis.md): an inbound effort the
    // model's profile does NOT accept is replaced by that profile's deliberate
    // DefaultEffort — NOT a nearest-accepted-neighbor guess. Anthropic's 'max' (no
    // Codex equivalent) is the motivating case: it must land on the profile default
    // (large → xhigh, small → high), never be silently down-clamped to medium.
    // expectedEffort == null means the coercion produced no effort AND (with no
    // reasoning_summary in the bag) Build emits NO reasoning object at all.

    [Theory]
    // large profile (gpt-5.3-codex): accepts none/low/medium/high/xhigh; DefaultEffort=xhigh.
    [InlineData("gpt-5.3-codex", "max", "xhigh")]     // Anthropic max, unaccepted → profile default xhigh (THE #2 fix)
    [InlineData("gpt-5.3-codex", "minimal", "xhigh")] // unaccepted → default (NOT neighbor 'low')
    [InlineData("gpt-5.3-codex", "none", "none")]     // accepted → kept verbatim
    [InlineData("gpt-5.3-codex", "medium", "medium")] // accepted → kept
    [InlineData("gpt-5.3-codex", "xhigh", "xhigh")]   // accepted by large → kept
    // The remaining large profile keeps the max-to-xhigh boundary.
    // xlarge profile (gpt-5.6 codenames): accept none/low/medium/high/xhigh/max,
    // reject minimal; DefaultEffort=xhigh. The distinguishing contract vs large:
    // 'max' is ACCEPTED, so Anthropic's top tier passes through VERBATIM instead of
    // being clamped to xhigh (Gpt56_Effort_ReProbe: max → 200). Only 'minimal' —
    // the one value the set rejects — falls back to the xhigh default.
    [InlineData("gpt-5.6-sol",   "max", "max")]         // ACCEPTED → verbatim (NOT clamped to xhigh like gpt-5.5)
    [InlineData("gpt-5.6-sol-fast", "max", "max")]
    [InlineData("gpt-5.6-luna",  "max", "max")]
    [InlineData("gpt-5.6-sol",   "xhigh", "xhigh")]     // accepted → kept
    [InlineData("gpt-5.6-sol",   "minimal", "xhigh")]   // the only rejected value → profile default xhigh
    [InlineData("gpt-5.6-sol-fast", "minimal", "xhigh")]
    [InlineData("gpt-5.6-luna",  "minimal", "xhigh")]   // per-row DefaultEffort guard: NOT max (the documented footgun)
    [InlineData("gpt-5.6-sol",   "none", "none")]       // accepted → kept
    // Astra accepts low..max and rejects both GPT-5.6-era boundary values.
    [InlineData("gpt-6-astra", "none", "low")]
    [InlineData("gpt-6-astra", "minimal", "low")]
    [InlineData("gpt-6-astra", "low", "low")]
    [InlineData("gpt-6-astra", "max", "max")]
    // GPT-6.1 Sol has the same independently probed effort boundary.
    [InlineData("gpt-6.1-sol", "none", "low")]
    [InlineData("gpt-6.1-sol", "minimal", "low")]
    [InlineData("gpt-6.1-sol", "ultra", "low")]
    [InlineData("gpt-6.1-sol", "low", "low")]
    [InlineData("gpt-6.1-sol", "max", "max")]
    [InlineData("gpt-5.4-nano", "minimal", "low")]
    [InlineData("gpt-5.4-nano", "max", "low")]
    [InlineData("gpt-5.4-nano", "ultra", "low")]
    [InlineData("gpt-5.4-nano", "none", "none")]
    [InlineData("gpt-6.1-terra", "minimal", "low")]
    [InlineData("gpt-6.1-terra", "ultra", "low")]
    [InlineData("gpt-6.1-terra", "none", "none")]
    [InlineData("gpt-6.1-terra", "max", "max")]
    [InlineData("mai-code-2-flash", "ultra", "low")]
    [InlineData("mai-code-2-flash", "none", "low")]
    [InlineData("mai-code-2-flash", "minimal", "minimal")]
    [InlineData("mai-code-2-flash", "max", "max")]
    [InlineData("gpt-6.2-astra", "none", "low")]
    [InlineData("gpt-6.2-astra", "ultra", "low")]
    [InlineData("gpt-6.2-astra", "max", "max")]
    [InlineData("gpt-6.2-sol", "minimal", "low")]
    [InlineData("gpt-6.2-sol", "ultra", "low")]
    [InlineData("gpt-6.2-sol", "max", "max")]
    [InlineData("gpt-5.6-luna-utility", "minimal", "low")]
    [InlineData("gpt-5.6-luna-utility", "none", "none")]
    [InlineData("gpt-5.6-luna-utility", "max", "max")]
    [InlineData("mai-code-2", "ultra", "low")]
    [InlineData("mai-code-2", "none", "none")]
    [InlineData("mai-code-2", "max", "max")]
    [InlineData("mai-code-2.1", "none", "none")]
    [InlineData("mai-code-2.1", "minimal", "low")]
    [InlineData("mai-code-2.1", "max", "max")]
    // small profile (MAI 1.1 Flash): accepts minimal/low/medium/high; DefaultEffort=high.
    [InlineData("mai-code-1.1-flash", "max", "high")]         // unaccepted → small default high
    [InlineData("mai-code-1.1-flash", "xhigh", "high")]       // unaccepted (small rejects xhigh) → default high
    [InlineData("mai-code-1.1-flash", "none", "high")]        // unaccepted (small rejects none) → default high (NOT dropped)
    [InlineData("mai-code-1.1-flash", "minimal", "minimal")]  // accepted → kept
    [InlineData("mai-code-1.1-flash", "medium", "medium")]    // accepted → kept
    // unknown model → below the fuzzy floor → no profile → passthrough unclamped
    // (a genuinely unrelated id borrows nothing; the router surfaced it elsewhere).
    [InlineData("totally-unknown-model", "minimal", "minimal")]
    [InlineData("totally-unknown-model", "max", "max")]     // no profile → 'max' passes through untouched
    // unknown-but-CLOSE Codex id → GetNearest borrows the nearest profile's default.
    // A Codex preview id borrows the large profile (default xhigh);
    // a close MAI Flash id borrows the small default high.
    [InlineData("gpt-5.3-codex-preview", "max", "xhigh")]
    [InlineData("mai-code-1.1-flash-preview", "max", "high")]
    // case-insensitivity: the accepted check is OrdinalIgnoreCase, so an accepted
    // value keeps its original case; an unaccepted value is replaced by the profile
    // default (emitted in the default's own case).
    [InlineData("gpt-5.3-codex", "MEDIUM", "MEDIUM")] // accepted case-insensitively → original case preserved
    [InlineData("gpt-5.3-codex", "MINIMAL", "xhigh")] // unaccepted → profile default xhigh
    public void CoerceEffort_FallsBackToProfileDefault(string model, string inboundEffort, string? expectedEffort)
    {
        var emitted = Emit(Ir(model, effort: inboundEffort));

        if (expectedEffort is null)
        {
            // Dropped effort + no summary → the whole reasoning object is omitted.
            Assert.Null(emitted["reasoning"]);
        }
        else
        {
            Assert.Equal(expectedEffort, emitted["reasoning"]!["effort"]!.GetValue<string>());
        }
    }

    // ── Tool drops: image_generation (uniform) + profile-driven custom policy ──

    /// <summary>Three-tool bag: function and custom survivors, plus image_generation to drop.</summary>
    private static JsonElement ToolsBag() => Bag("""
        {
          "tools": [
            { "type": "function", "name": "shell", "parameters": { "type": "object" } },
            { "type": "image_generation" },
            { "type": "custom", "name": "apply_patch", "format": { "type": "grammar" } }
          ]
        }
        """);

    [Theory]
    [InlineData("gpt-5.3-codex", true, 2)]                 // large: custom kept → function + custom
    [InlineData("mai-code-1.1-flash", true, 2)]         // 2026-10-02 direct live probe: custom accepted
    public void WriteToolsWithDrops_DropsImageGen_AndHonorsCustomCapability(string model, bool customKept, int expectedCount)
    {
        var emitted = Emit(Ir(model, bag: ToolsBag()));
        var tools = emitted["tools"]!.AsArray();
        var types = tools.Select(t => t!["type"]!.GetValue<string>()).ToList();

        // image_generation is a uniform 400 → always dropped.
        Assert.DoesNotContain("image_generation", types);
        // The function sibling is always kept, byte-faithfully.
        Assert.Contains("function", types);
        var fn = tools.First(t => t!["type"]!.GetValue<string>() == "function");
        Assert.Equal("shell", fn!["name"]!.GetValue<string>());
        // custom: kept for every currently live profile; RejectsCustomTools remains
        // available for a future backend-specific rejection.
        Assert.Equal(customKept, types.Contains("custom"));

        Assert.Equal(expectedCount, tools.Count);
    }

    [Fact]
    public void WriteToolsWithDrops_DropsCustomWhenExactProfileRejectsIt()
    {
        var rejectingCatalog = new CodexModelProfileCatalog(
        [
            new CodexModelProfile
            {
                CanonicalId = "gpt-contract-rejects-custom",
                AcceptedEfforts = ["high"],
                DefaultEffort = "high",
                RejectsCustomTools = true,
            },
        ]);

        var emitted = JsonNode.Parse(ResponsesRequestBuilder.Build(
            Ir("gpt-contract-rejects-custom", bag: ToolsBag()),
            rejectingCatalog).Body)!.AsObject();
        var types = emitted["tools"]!.AsArray()
            .Select(tool => tool!["type"]!.GetValue<string>())
            .ToArray();

        Assert.Equal(["function"], types);
    }

    // ── max_output_tokens round-trip (P2's fix: emit only when MaxTokens > 0) ────

    [Theory]
    [InlineData(0, false)]      // Codex omits it → IR MaxTokens 0 → no field emitted
    [InlineData(2048, true)]    // a Codex that sends it → IR MaxTokens carries → emitted
    public void MaxOutputTokens_EmittedOnlyWhenPositive(int maxTokens, bool expectPresent)
    {
        var emitted = Emit(Ir("gpt-5.3-codex", maxTokens: maxTokens));

        if (expectPresent)
            Assert.Equal(maxTokens, emitted["max_output_tokens"]!.GetValue<int>());
        else
            Assert.Null(emitted["max_output_tokens"]);
    }

    // ── service_tier strip (uniform 400) — siblings untouched ───────────────────

    [Fact]
    public void ServiceTier_AlwaysStripped_SiblingsKept()
    {
        var bag = Bag("""{ "service_tier": "default", "prompt_cache_key": "abc" }""");
        var emitted = Emit(Ir("gpt-5.3-codex", bag: bag));

        Assert.Null(emitted["service_tier"]);                            // stripped
        Assert.Equal("abc", emitted["prompt_cache_key"]!.GetValue<string>()); // sibling verbatim
    }

    // ── store: stripped only when true (Codex sends false → harmless, keep) ─────

    [Theory]
    [InlineData(true, false)]   // store:true → stripped
    [InlineData(false, true)]   // store:false → kept (value false)
    public void Store_StrippedOnlyWhenTrue(bool storeValue, bool expectKept)
    {
        var storeJson = storeValue ? "true" : "false";
        var bag = Bag($$"""{ "store": {{storeJson}}, "prompt_cache_key": "abc" }""");
        var emitted = Emit(Ir("gpt-5.3-codex", bag: bag));

        Assert.Equal("abc", emitted["prompt_cache_key"]!.GetValue<string>()); // sibling survives either way

        if (expectKept)
        {
            Assert.NotNull(emitted["store"]);
            Assert.False(emitted["store"]!.GetValue<bool>());
        }
        else
        {
            Assert.Null(emitted["store"]);
        }
    }
}
