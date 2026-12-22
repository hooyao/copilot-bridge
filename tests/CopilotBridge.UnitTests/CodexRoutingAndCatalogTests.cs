using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CopilotBridge.UnitTests;

/// <summary>
/// Codex routing + profile catalog (change 3, tasks 2.1/2.3; extended 2026-07/08 with
/// the gpt-5.6 codename slots and gpt-6-astra). Asserts that the exact Codex/Responses model
/// ids resolve to the native <c>/responses</c> backend (not the legacy
/// <c>/chat/completions</c>), that <c>Normalize</c> no-ops on them (so the
/// snapshot-keyed lookups hit), and that the <see cref="CodexModelProfileCatalog"/>
/// rows match the live-probed effort profiles (large / small / xlarge). CI-safe —
/// pure logic, no network.
/// </summary>
public class CodexRoutingAndCatalogTests
{
    private static readonly CopilotModelRegistry Registry = new();

    public static IEnumerable<object[]> CodexIds() => new[]
    {
        new object[] { "gpt-5.3-codex" },
        new object[] { "gpt-5.6-luna" },
        new object[] { "gpt-5.6-sol" },
        new object[] { "gpt-5.6-sol-fast" },
        new object[] { "gpt-6-astra" },
        new object[] { "gpt-6-luna" },
        new object[] { "gpt-6-sol" },
        new object[] { "gpt-6.1-sol" },
        new object[] { "gpt-6.2-astra" },
        new object[] { "gpt-6.2-sol" },
        new object[] { "gpt-6.3-astra" },
        new object[] { "gpt-5.6-luna-utility" },
        new object[] { "mai-code-2" },
        new object[] { "mai-code-2.1" },
        new object[] { "gpt-5.4-nano" },
        new object[] { "gpt-6.1-terra" },
        new object[] { "mai-code-2-flash" },
        new object[] { "mai-code-1.1-flash" },
    };

    [Theory]
    [MemberData(nameof(CodexIds))]
    public void CodexIds_RouteToResponsesBackend(string id)
    {
        var target = Registry.Resolve(id);
        Assert.NotNull(target);
        Assert.Equal(BackendVendor.CopilotResponses, target!.Vendor);
        Assert.Equal("/responses", target.Endpoint);
        Assert.Equal(id, target.ModelId);
    }

    [Fact]
    public void RetiredMaiPicker_HasNoRouteOrProfile()
    {
        Assert.Null(Registry.Resolve("mai-code-1-flash-picker"));
        Assert.Null(new CodexModelProfileCatalog().Get("mai-code-1-flash-picker"));
    }

    // Both live integrator probes return model_not_supported for these ids.
    // Old client catalogs may still name them, but cannot make them available.
    [Theory]
    [InlineData("gpt-5.4")]
    [InlineData("gpt-5.4-mini")]
    [InlineData("gpt-5.5")]
    [InlineData("gpt-5.6-terra")]
    [InlineData("gpt-5-mini")]
    public void NovemberRetiredIds_HaveNoResponsesRouteOrProfile(string id)
    {
        Assert.Null(new CodexModelProfileCatalog().Get(id));
        Assert.NotEqual(BackendVendor.CopilotResponses, Registry.Resolve(id)?.Vendor);
    }

    // Contract: exact live effort choices pass through; unsupported efforts
    // use low, and custom tools and structured image outputs remain available.
    [Theory]
    [InlineData("gpt-6.2-astra", "low,medium,high,xhigh,max")]
    [InlineData("gpt-6.2-sol", "low,medium,high,xhigh,max")]
    [InlineData("gpt-5.6-luna-utility", "none,low,medium,high,xhigh,max")]
    [InlineData("mai-code-2", "none,low,medium,high,xhigh,max")]
    public void NovemberProfiles_UseExactProbedContract(string id, string efforts)
    {
        var profile = Assert.IsType<CodexModelProfile>(new CodexModelProfileCatalog().Get(id));
        Assert.Equal(efforts.Split(','), profile.AcceptedEfforts);
        Assert.Equal("low", profile.DefaultEffort);
        Assert.False(profile.RejectsCustomTools);
        Assert.False(profile.RejectsMinimalWithWebSearch);
        Assert.True(profile.SupportsMultimodalFunctionOutput);
    }

    [Theory]
    [InlineData("mai-code-1.1-flash", true)]
    [InlineData("mai-code-2-flash", true)]
    [InlineData("gpt-6.1-sol", false)]
    [InlineData("gpt-5.3-codex", false)]
    public void MinimalWithWebSearchFact_IsPerExactModel(string id, bool rejectsCombination)
    {
        var profile = Assert.IsType<CodexModelProfile>(new CodexModelProfileCatalog().Get(id));
        Assert.Equal(rejectsCombination, profile.RejectsMinimalWithWebSearch);
        if (rejectsCombination)
            Assert.Contains("low", profile.AcceptedEfforts);
    }

    [Theory]
    [MemberData(nameof(CodexIds))]
    public void Normalize_NoOpsOnCodexIds(string id)
    {
        // The catalog + routing key on the normalized id; if Normalize mutated a
        // Codex id, every snapshot-derived lookup would miss. Codex sends already-
        // dotted slugs with no date suffix, so Normalize must be identity.
        Assert.Equal(id, CopilotModelRegistry.Normalize(id));
    }

    [Fact]
    public void NonCodexGptId_StillRoutesToOpenAiChat()
    {
        // A gpt id NOT in the Codex set keeps the existing CopilotOpenAi routing —
        // the Codex match is an explicit allowlist, not a gpt- prefix takeover.
        var target = Registry.Resolve("gpt-4o");
        Assert.NotNull(target);
        Assert.Equal(BackendVendor.CopilotOpenAi, target!.Vendor);
        Assert.Equal("/chat/completions", target.Endpoint);
    }

    [Fact]
    public void ClaudeIds_Unaffected_StillAnthropic()
    {
        var target = Registry.Resolve("claude-opus-4-8");
        Assert.NotNull(target);
        Assert.Equal(BackendVendor.CopilotAnthropic, target!.Vendor);
        Assert.Equal("/v1/messages", target.Endpoint);
    }

    /// <summary>
    /// claude-sonnet-5 (added in the 2026 reconciliation) routes to the Anthropic
    /// <c>/v1/messages</c> backend like every other claude id, and Normalize is
    /// identity on the bare id (no consecutive digit-pair to merge, no date suffix)
    /// — so the ModelProfileCatalog lookup keyed on the normalized id hits. A
    /// hypothetical dated form strips its 8-digit suffix back to claude-sonnet-5.
    /// </summary>
    [Theory]
    [InlineData("claude-sonnet-5", "claude-sonnet-5")]
    [InlineData("claude-sonnet-5-20260601", "claude-sonnet-5")]
    public void Sonnet5_NormalizesToCanonical_AndRoutesToAnthropic(string sent, string expected)
    {
        Assert.Equal(expected, CopilotModelRegistry.Normalize(sent));

        var target = Registry.Resolve(sent);
        Assert.NotNull(target);
        Assert.Equal(BackendVendor.CopilotAnthropic, target!.Vendor);
        Assert.Equal("/v1/messages", target.Endpoint);
        Assert.Equal(expected, target.ModelId);
    }

    // ── Catalog rows match the change-2 contract snapshot ────────────────────

    [Theory]
    [InlineData("gpt-5.3-codex", "none,low,medium,high,xhigh", false, true)]
    // xlarge = large + max (the gpt-5.6 codenames; Gpt56_Effort_ReProbe: max → 200).
    [InlineData("gpt-5.6-luna",  "none,low,medium,high,xhigh,max", false, true)]
    [InlineData("gpt-5.6-sol",   "none,low,medium,high,xhigh,max", false, true)]
    [InlineData("gpt-5.6-sol-fast", "none,low,medium,high,xhigh,max", false, true)]
    // Astra rejects both none and minimal; all remaining public tiers are accepted live.
    [InlineData("gpt-6-astra",    "low,medium,high,xhigh,max", false, true)]
    [InlineData("gpt-6-luna",     "none,low,medium,high,xhigh,max", false, true)]
    [InlineData("gpt-6-sol",      "none,low,medium,high,xhigh,max", false, true)]
    [InlineData("gpt-6.1-sol",    "low,medium,high,xhigh,max", false, true)]
    [InlineData("gpt-5.4-nano",   "none,low,medium,high,xhigh", false, true)]
    [InlineData("gpt-6.1-terra",  "none,low,medium,high,xhigh,max", false, true)]
    [InlineData("mai-code-2-flash", "minimal,low,medium,high,xhigh,max", false, true)]
    [InlineData("mai-code-2.1", "none,low,medium,high,xhigh,max", false, false)]
    [InlineData("mai-code-1.1-flash", "minimal,low,medium,high", false, true)]
    public void Catalog_ProfilesMatchLiveContract(
        string id,
        string expectedEfforts,
        bool rejectsCustom,
        bool supportsMultimodalFunctionOutput)
    {
        var catalog = new CodexModelProfileCatalog();
        var profile = catalog.Get(id);
        Assert.NotNull(profile);
        Assert.Equal(expectedEfforts.Split(','), profile!.AcceptedEfforts);
        Assert.Equal(rejectsCustom, profile.RejectsCustomTools);
        Assert.Equal(supportsMultimodalFunctionOutput, profile.SupportsMultimodalFunctionOutput);
    }

    /// <summary>
    /// Pins exact live <c>max</c> acceptance. The gpt-5.6 codenames and Astra
    /// accept it; every older large/small profile rejects it.
    /// </summary>
    [Theory]
    [InlineData("gpt-5.6-luna", true)]
    [InlineData("gpt-5.6-sol", true)]
    [InlineData("gpt-5.6-sol-fast", true)]
    [InlineData("gpt-6-astra", true)]
    [InlineData("gpt-6-luna", true)]
    [InlineData("gpt-6-sol", true)]
    [InlineData("gpt-6.1-sol", true)]
    [InlineData("gpt-5.3-codex", false)]   // large — rejects max
    public void Catalog_MaxAcceptanceMatchesLiveContract(string id, bool acceptsMax)
    {
        var profile = new CodexModelProfileCatalog().Get(id);
        Assert.NotNull(profile);
        Assert.Equal(acceptsMax, profile!.AcceptedEfforts.Contains("max"));
    }

    [Fact]
    public void Catalog_HasAllReviewedModels_AndUniformCoercions()
    {
        var catalog = new CodexModelProfileCatalog();
        Assert.Equal(CodexIds().Select(row => (string)row[0]).Order(StringComparer.Ordinal), catalog.KnownIds);
        // The three uniform coercions are catalog-level facts (apply to every model).
        Assert.True(CodexModelProfileCatalog.StripsServiceTier);
        Assert.True(CodexModelProfileCatalog.StripsStoreTrue);
        Assert.True(CodexModelProfileCatalog.DropsImageGenerationTool);
    }

    [Fact]
    public void Catalog_AstraUsesLowForUnsupportedLegacyEfforts()
    {
        var profile = Assert.IsType<CodexModelProfile>(
            new CodexModelProfileCatalog().Get("gpt-6-astra"));

        Assert.Equal("low", profile.DefaultEffort);
    }

    [Fact]
    public void Catalog_UnknownModel_ReturnsNull()
    {
        var catalog = new CodexModelProfileCatalog();
        Assert.Null(catalog.Get("gpt-9-imaginary"));
    }

    // ── GetNearest: best-effort fuzzy fallback (Get stays exact-only) ─────────

    [Fact]
    public void Catalog_GetNearest_UnknownButCloseGptId_BorrowsNearestGptProfile()
    {
        // A gpt id newer than the catalog borrows the nearest gpt profile's rules
        // (Get would return null; GetNearest returns a real profile), so its
        // effort/tool coercion is applied instead of unclamped passthrough.
        var catalog = new CodexModelProfileCatalog();
        var profile = catalog.GetNearest("gpt-5.6", out var matched, out var score);
        Assert.NotNull(profile);
        Assert.StartsWith("gpt-", matched);
        Assert.True(score >= ModelNameMatcher.DefaultMinSimilarity, $"score {score} below floor");
    }

    [Fact]
    public void Catalog_GetNearest_DissimilarId_ReturnsNull()
    {
        // A genuinely unrelated id stays a miss even under GetNearest — the caller
        // keeps its unclamped-passthrough / hard-error behavior.
        var catalog = new CodexModelProfileCatalog();
        Assert.Null(catalog.GetNearest("totally-unrelated-thing", out _, out _));
    }

    // ── H1: registering the Codex strategy must not perturb /cc routing ───────
    // The shared StrategyRegistry now holds BOTH the Anthropic passthrough and
    // the Codex/Responses strategy. A claude target must still select Anthropic;
    // a gpt target selects Codex. This is the routing half of the hot-path
    // byte-equality guarantee (the serialization half is change-1's H1).

    [Fact]
    public void H1_SharedRegistry_RoutesByVendor_CcUnaffected()
    {
        var sharedCtx = new BridgeContext<MessagesRequest>();
        var anthropic = new CopilotBridge.Cli.Pipeline.Strategies.Anthropic.CopilotMessagesPassthroughStrategy(
            copilot: null!,
            ctx: sharedCtx,
            audit: TestAudit.Create(false),
            timeout: Microsoft.Extensions.Options.Options.Create(
                new CopilotBridge.Cli.Hosting.Options.UpstreamTimeoutOptions
                {
                    FirstByteTimeoutSeconds = 0,
                    StreamIdleTimeoutSeconds = 0,
                }),
            log: NullLogger<CopilotBridge.Cli.Pipeline.Strategies.Anthropic.CopilotMessagesPassthroughStrategy>.Instance);
        var codex = new CopilotBridge.Cli.Pipeline.Strategies.Codex.CopilotResponsesStrategy(
            copilot: null!, profiles: new CodexModelProfileCatalog(),
            ctx: sharedCtx,
            audit: TestAudit.Create(false),
            timeout: Microsoft.Extensions.Options.Options.Create(
                new CopilotBridge.Cli.Hosting.Options.UpstreamTimeoutOptions
                {
                    FirstByteTimeoutSeconds = 0,
                    StreamIdleTimeoutSeconds = 0,
                }),
            log: NullLogger<CopilotBridge.Cli.Pipeline.Strategies.Codex.CopilotResponsesStrategy>.Instance);

        var registry = new CopilotBridge.Cli.Pipeline.Strategies.StrategyRegistry<MessagesRequest>(
            new CopilotBridge.Cli.Pipeline.Strategies.IUpstreamStrategy<MessagesRequest>[] { anthropic, codex });

        // A claude target → the Anthropic passthrough (unchanged by Codex registration).
        var ccTarget = new RouteTarget(BackendVendor.CopilotAnthropic, "/v1/messages", "claude-opus-4.8");
        Assert.Same(anthropic, registry.Resolve(ccTarget));

        // A gpt target → the Codex strategy.
        var codexTarget = new RouteTarget(BackendVendor.CopilotResponses, "/responses", "gpt-5.3-codex");
        Assert.Same(codex, registry.Resolve(codexTarget));
    }
}
