namespace CopilotBridge.Cli.Pipeline.Routing;

/// <summary>
/// Hand-curated catalog of <see cref="CodexModelProfile"/>s — one per Copilot
/// <c>/responses</c> model the bridge serves. The Responses-side analog of
/// <see cref="ModelProfileCatalog"/>. Every row is sourced from the live contract
/// snapshot (<c>docs/copilot-responses-contract-snapshot.json</c>, change 2);
/// the B2/B3 contract sweep goes red when the snapshot or catalog moves,
/// prompting a reconcile here.
/// </summary>
/// <remarks>
/// <para>Lookup is by canonical id (post-<see cref="CopilotModelRegistry.Normalize"/>,
/// which no-ops on the Codex ids). An exact miss falls back to the <b>nearest
/// known profile</b> via <see cref="GetNearest"/> (fuzzy match,
/// <see cref="ModelNameMatcher"/>) so a Copilot Responses model newer than this
/// build borrows the closest known model's effort-clamp + custom-tool-drop rules
/// instead of passing through unclamped; only an id too dissimilar to any known
/// model is a hard, surfaced error (<see cref="UnknownModelException"/>). The
/// catalog stays the source of probed truth — fuzzy matching is a best-effort
/// bridge until a real profile is added, not a substitute for probing.</para>
/// <para>Three uniform coercions apply to EVERY model (research §2.3/§2.4), so
/// they live as catalog-level facts rather than per-row flags: strip
/// <c>service_tier</c>, strip <c>store:true</c>, and drop the
/// <c>image_generation</c> tool (Copilot 400s each shape). T2 applies all three.</para>
/// </remarks>
internal sealed class CodexModelProfileCatalog
{
    private readonly Dictionary<string, CodexModelProfile> _byId;
    private readonly IReadOnlyList<string> _knownIds;

    public CodexModelProfileCatalog()
    {
        _byId = BuildDefault().ToDictionary(p => p.CanonicalId, StringComparer.OrdinalIgnoreCase);
        _knownIds = SortedIds(_byId);
    }

    /// <summary>Test-only: build from an explicit profile set.</summary>
    internal CodexModelProfileCatalog(IEnumerable<CodexModelProfile> profiles)
    {
        _byId = profiles.ToDictionary(p => p.CanonicalId, StringComparer.OrdinalIgnoreCase);
        _knownIds = SortedIds(_byId);
    }

    private static IReadOnlyList<string> SortedIds(Dictionary<string, CodexModelProfile> byId)
    {
        var ids = new List<string>(byId.Keys);
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    /// <summary>Profile for <paramref name="canonicalId"/>, or null if unknown.</summary>
    public CodexModelProfile? Get(string canonicalId) =>
        _byId.TryGetValue(canonicalId, out var p) ? p : null;

    /// <summary>
    /// Best-effort fallback: the profile whose canonical id is <b>most similar</b>
    /// to <paramref name="canonicalId"/> (Jaccard via <see cref="ModelNameMatcher"/>),
    /// or null below the similarity floor. The Responses-side analog of
    /// <see cref="ModelProfileCatalog.GetNearest"/> — lets a Codex model newer than
    /// this build's catalog borrow the nearest known model's effort-clamp +
    /// custom-tool-drop rules rather than passing through unclamped (which risks a
    /// Copilot 400/500). The real model id still goes on the wire.
    /// <para><paramref name="matchedId"/> / <paramref name="score"/> report the
    /// nearest candidate <b>whether or not it cleared the floor</b>, so a
    /// below-floor caller can surface it in the error; only empty inputs leave them
    /// empty / 0.</para>
    /// </summary>
    public CodexModelProfile? GetNearest(string canonicalId, out string matchedId, out double score)
    {
        var best = ModelNameMatcher.FindBest(canonicalId, _knownIds, out score);
        matchedId = best ?? "";
        if (best is null || score < ModelNameMatcher.DefaultMinSimilarity) return null;
        return Get(best);
    }

    /// <summary>All known canonical ids, sorted (cached — <c>_byId</c> is immutable
    /// after construction). Used in the unknown-model error body and by the fuzzy
    /// matcher's candidate set.</summary>
    public IReadOnlyList<string> KnownIds => _knownIds;

    public int Count => _byId.Count;

    /// <summary>
    /// True for the three uniform coercions every Responses model needs. Named
    /// catalog-level facts so T2 reads them by intent and a future per-model
    /// exception is a one-line change.
    /// </summary>
    public static readonly bool StripsServiceTier = true;
    public static readonly bool StripsStoreTrue = true;
    public static readonly bool DropsImageGenerationTool = true;

    /// <summary>
    /// The baseline profile set, row-by-row from
    /// <c>docs/copilot-responses-contract-snapshot.json</c> (seeded 2026-06-15,
    /// Enterprise), with <c>mai-code-1.1-flash</c> probed directly 2026-10-02
    /// (see its row) and the <c>gpt-5.6</c> codename slots probed directly 2026-07/08
    /// (see their rows), <c>gpt-6-astra</c> probed directly 2026-09-07, and
    /// <c>gpt-6-luna</c>/<c>gpt-6-sol</c> probed directly 2026-09-23.
    /// Four effort profiles:
    /// <list type="bullet">
    ///   <item><b>large</b> — <c>gpt-5.3-codex</c>, <c>gpt-5.4-nano</c>: accept
    ///         <c>none/low/medium/high/xhigh</c>, reject <c>minimal</c>.</item>
    ///   <item><b>xlarge</b> — <c>gpt-5.6-luna</c>, <c>gpt-5.6-sol</c>,
    ///         <c>gpt-5.6-sol-fast</c>, <c>gpt-5.6-luna-utility</c>:
    ///         <b>large + <c>max</c></b> — the first Codex
    ///         models to accept <c>max</c> (<c>Gpt56_Effort_ReProbe</c>: max → 200,
    ///         minimal → 400). So Anthropic's top tier passes through instead of
    ///         being clamped to <c>xhigh</c>.</item>
    ///   <item><b>small</b> — <c>mai-code-1.1-flash</c>: accept
    ///         <c>minimal/low/medium/high</c>, reject <c>none</c> AND <c>xhigh</c>
    ///         (the inverse of large at the boundaries).</item>
    ///   <item><b>Astra</b> — accepts <c>low/medium/high/xhigh/max</c>, rejects
    ///         both <c>none</c> and <c>minimal</c>, and falls back to
    ///         <c>low</c> per the official migration guidance.</item>
    /// </list>
    /// No current model rejects custom tools; the flag remains available for a
    /// future model-specific backend constraint.
    /// </summary>
    private static IEnumerable<CodexModelProfile> BuildDefault()
    {
        // Structured multimodal function output was probed independently on every
        // exact profile (ExactProfiles_StructuredImageFunctionOutput_ProbeAcceptance,
        // 2026-08-28). Every OpenAI model below understood the red test image;
        // The retired mai-code-1-flash-picker answered "blue", so it took the
        // compatibility string fallback. Its live replacement was probed below.
        // ── "large" effort profile: accept none/low/medium/high/xhigh, reject minimal ──
        // DefaultEffort=xhigh: an unaccepted inbound effort falls back to xhigh —
        // the large profile's top accepted tier — with a WARNING in CoerceEffort.
        // For THIS profile Anthropic's 'max' has no equivalent (large tops out at
        // xhigh), so 'max' lands on the fallback; the "xlarge" profile below DOES
        // accept 'max', so there it passes through instead.
        string[] large = ["none", "low", "medium", "high", "xhigh"];
        yield return new CodexModelProfile { CanonicalId = "gpt-5.3-codex", AcceptedEfforts = large, DefaultEffort = "xhigh", SupportsMultimodalFunctionOutput = true };

        // ── "xlarge" effort profile: accept none/low/medium/high/xhigh/max, reject minimal ──
        // The gpt-5.6 codename slots (luna/sol/sol-fast/terra) are the first Codex models to
        // accept 'max' — every effort axis RE-PROBED directly 2026-07/08
        // (ResponsesProbe.Gpt56_Effort_ReProbe): null/none/low/medium/high/xhigh/max
        // → 200, minimal → 400. This EXTENDS "large" with max, so Anthropic's top
        // tier (which large clamps to xhigh) now passes through verbatim on these.
        // TRAP the sync skill warns of: the 400 body for 'minimal' lists supported
        // = [none,low,medium,high,xhigh] — OMITTING max — yet max live-probes 200.
        // The advertised list lies; the probe is ground truth. So AcceptedEfforts
        // includes max even though Copilot's own error message doesn't.
        // DefaultEffort=xhigh (NOT max): the only inbound value not in the set is
        // Codex's 'minimal'; clamping an unrecognized effort to the costliest tier
        // is a footgun, so fall back to xhigh (large's top) — max is reserved for
        // an explicit request, which now passes through as-is.
        // Custom tools ACCEPTED (Gpt56_Tool_ReProbe: function / custom apply_patch /
        // web_search → 200; image_generation → 400 but that's the catalog-level
        // uniform drop, not a per-model flag) → RejectsCustomTools stays false.
        string[] xlarge = ["none", "low", "medium", "high", "xhigh", "max"];
        yield return new CodexModelProfile { CanonicalId = "gpt-5.6-luna",  AcceptedEfforts = xlarge, DefaultEffort = "xhigh", SupportsMultimodalFunctionOutput = true };
        // A direct two-turn function-output probe (2026-08-06) sent a generated red
        // PNG as output:[{type:input_text},{type:input_image}] and sol answered
        // exactly "red" (200). This proves a capability that ordinary top-level
        // vision probes do not. The 2026-08-28 exact-profile sweep subsequently
        // proved this capability for Luna and Terra too; the retired MAI picker
        // remained false at that date. MAI 1.1 was later probed true below.
        yield return new CodexModelProfile
        {
            CanonicalId = "gpt-5.6-sol",
            AcceptedEfforts = xlarge,
            DefaultEffort = "xhigh",
            SupportsMultimodalFunctionOutput = true,
        };
        // Added 2026-08-28 from direct live evidence:
        // Gpt56_Effort_ReProbe accepts none/low/medium/high/xhigh/max and rejects
        // minimal; Gpt56_Tool_ReProbe accepts function/custom/web_search and
        // rejects only the catalog-wide image_generation tool;
        // Gpt56SolFamily_StructuredImageFunctionOutput_IsAcceptedAndUnderstood
        // completes the exact two-turn structured image-output loop as "red".
        yield return new CodexModelProfile
        {
            CanonicalId = "gpt-5.6-sol-fast",
            AcceptedEfforts = xlarge,
            DefaultEffort = "xhigh",
            SupportsMultimodalFunctionOutput = true,
        };

        // ── Astra profile: accept low/medium/high/xhigh/max; reject none+minimal ──
        // Every effort was live-probed directly 2026-09-07
        // (ResponsesProbe.Gpt6Astra_Effort_ReProbe): null/low/medium/high/xhigh/max
        // → 200; none/minimal/ultra → 400. DefaultEffort=low is deliberate:
        // OpenAI's Astra migration guide says legacy none/minimal callers should
        // start at low, and the live endpoint accepts it. Function/custom/web-search
        // tools are accepted; image_generation remains the catalog-wide rejection
        // (Gpt6Astra_Tool_ReProbe). The exact two-turn structured image-output
        // probe returned 200/200 and identified the image as red.
        yield return new CodexModelProfile
        {
            CanonicalId = "gpt-6-astra",
            AcceptedEfforts = ["low", "medium", "high", "xhigh", "max"],
            DefaultEffort = "low",
            SupportsMultimodalFunctionOutput = true,
        };

        // December2026_AstraCandidateContract_Probe confirmed the fixed effort
        // levels, custom tools, and two-turn structured image tool output.
        yield return new CodexModelProfile
        {
            CanonicalId = "gpt-6.3-astra",
            AcceptedEfforts = ["low", "medium", "high", "xhigh", "max", "disabled"],
            DefaultEffort = "low",
            SupportsMultimodalFunctionOutput = true,
        };

        // ── GPT-6 Luna/Sol: xlarge effort profile ──
        // Direct live probes on both exact ids (2026-09-23) accepted
        // none/low/medium/high/xhigh/max and rejected minimal/ultra. Function,
        // custom grammar, web-search, reasoning summary/encrypted reasoning,
        // prompt cache, and structured multimodal function output were accepted;
        // store:true, service_tier, and image_generation retained the uniform
        // catalog-wide rejections. The unsupported fallback stays xhigh so an
        // explicit max passes through while a rejected value is not promoted.
        yield return new CodexModelProfile
        {
            CanonicalId = "gpt-6-luna",
            AcceptedEfforts = xlarge,
            DefaultEffort = "xhigh",
            SupportsMultimodalFunctionOutput = true,
        };
        yield return new CodexModelProfile
        {
            CanonicalId = "gpt-6-sol",
            AcceptedEfforts = xlarge,
            DefaultEffort = "xhigh",
            SupportsMultimodalFunctionOutput = true,
        };

        // Gpt61Sol_Effort_ReProbe (2026-10-02): null/low/medium/high/xhigh/max
        // -> 200; none/minimal/ultra -> 400. The fallback is low, the least
        // expensive accepted tier. Gpt61Sol_Tool_ReProbe accepted function,
        // custom apply_patch and web_search; image_generation retained the
        // catalog-wide rejection. Gpt61Sol_StructuredImageFunctionOutput_
        // ProbeAcceptance completed 200/200 and answered red.
        yield return new CodexModelProfile
        {
            CanonicalId = "gpt-6.1-sol",
            AcceptedEfforts = ["low", "medium", "high", "xhigh", "max"],
            DefaultEffort = "low",
            SupportsMultimodalFunctionOutput = true,
        };

        // November2026_CandidateContracts_Probe (2026-11-18): both exact
        // GPT-6.2 ids accept low/medium/high/xhigh/max and reject
        // none/minimal/ultra. Function/custom/web-search tools and two-turn
        // structured image output succeed; the uniform rejections still apply.
        // Low is the deliberate least-expensive accepted fallback.
        foreach (var id in new[] { "gpt-6.2-astra", "gpt-6.2-sol" })
            yield return new CodexModelProfile
            {
                CanonicalId = id,
                AcceptedEfforts = ["low", "medium", "high", "xhigh", "max"],
                DefaultEffort = "low",
                SupportsMultimodalFunctionOutput = true,
            };

        // The same exact-id sweep accepts none/low/medium/high/xhigh/max on
        // Utility and MAI 2, rejecting minimal/ultra. Neither has a reviewed
        // official Codex resource, so these rows establish inference routing
        // without synthesizing picker metadata.
        foreach (var id in new[] { "gpt-5.6-luna-utility", "mai-code-2" })
            yield return new CodexModelProfile
            {
                CanonicalId = id,
                AcceptedEfforts = xlarge,
                DefaultEffort = "low",
                SupportsMultimodalFunctionOutput = true,
            };

        // October2026_CandidateContracts_Probe (2026-10-27) uses the same
        // per-model effort/field/tool/image-output probes as the B2/B3 sweep.
        // Nano accepts none/low/medium/high/xhigh; minimal/max/ultra are rejected.
        // Terra additionally accepts max (and none, contrary to its advertised
        // effort set), but rejects minimal/ultra. Unsupported values fall back
        // to the least expensive accepted reasoning tier, low.
        yield return new CodexModelProfile
        {
            CanonicalId = "gpt-5.4-nano",
            AcceptedEfforts = large,
            DefaultEffort = "low",
            SupportsMultimodalFunctionOutput = true,
        };
        yield return new CodexModelProfile
        {
            CanonicalId = "gpt-6.1-terra",
            AcceptedEfforts = xlarge,
            DefaultEffort = "low",
            SupportsMultimodalFunctionOutput = true,
        };
        // ResponsesProbe.ProbeResponsesModelFactsAsync (2026-12-22): 2.1
        // accepts none but rejects minimal. MultimodalFunctionOutputProbe
        // repeatedly returned black for the red tool image on this exact ID.
        yield return new CodexModelProfile
        {
            CanonicalId = "mai-code-2.1",
            AcceptedEfforts = xlarge,
            DefaultEffort = "low",
            SupportsMultimodalFunctionOutput = false,
        };

        // The same sweep and a captured streaming Pi request confirmed
        // Flash now rejects none. Minimal works without web search.
        yield return new CodexModelProfile
        {
            CanonicalId = "mai-code-2-flash",
            AcceptedEfforts = ["minimal", "low", "medium", "high", "xhigh", "max"],
            DefaultEffort = "low",
            RejectsMinimalWithWebSearch = true,
            SupportsMultimodalFunctionOutput = true,
        };

        // ── "small" effort profile: accept minimal/low/medium/high, reject none+xhigh ──
        // DefaultEffort=high: small rejects xhigh, so its fallback is 'high' (its
        // top accepted tier) — an inbound 'max'/'xhigh' lands here.
        string[] small = ["minimal", "low", "medium", "high"];
        // Minimal alone is accepted; minimal + web_search is rejected on this
        // exact id (2026-10-02 live probes and real Codex request replays).
        // The old -picker id is unavailable to vscode-chat (2026-10-02 exact-id
        // liveness 400); mai-code-1.1-flash is live on /responses. Its direct
        // effort probe accepts null/minimal/low/medium/high and rejects
        // none/xhigh/max/ultra. Function, custom apply_patch, and web_search
        // returned 200; image_generation retained the catalog-wide 400.
        // Mai11Flash_StructuredImageFunctionOutput_ProbeAcceptance completed both
        // turns (200/200) and answered the red image correctly, unlike -picker.
        yield return new CodexModelProfile
        {
            CanonicalId = "mai-code-1.1-flash",
            AcceptedEfforts = small,
            DefaultEffort = "high",
            RejectsMinimalWithWebSearch = true,
            SupportsMultimodalFunctionOutput = true,
        };
    }
}
