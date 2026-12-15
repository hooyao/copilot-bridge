using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using CopilotBridge.Cli.Catalogs.Codex;
using CopilotBridge.Cli.Models.Codex;
using CopilotBridge.Cli.Models.Copilot;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CopilotBridge.UnitTests;

/// <summary>
/// Contract: a remote Codex entry replaces the client's complete same-slug
/// entry. Therefore the bridge must start with the reviewed release catalog,
/// change only backend-owned facts, and fail closed whenever the version,
/// route, live endpoint, or limits do not prove an uplift is safe.
/// </summary>
public sealed class CodexModelCatalogContractTests
{
    private static readonly HashSet<string> BackendOwnedProperties = new(StringComparer.Ordinal)
    {
        "supported_in_api",
        "visibility",
        "context_window",
        "max_context_window",
        "auto_compact_token_limit",
        "auto_review_model_override",
    };

    [Fact]
    public void CapturedOfficialFixtureIsACompleteExactVersionBaseline()
    {
        var baseline = LoadBaseline();

        Assert.Equal("0.144.1", baseline.SourceVersion);
        Assert.Matches("^[0-9a-f]{64}$", baseline.SourceDigest);
        Assert.Equal(8, baseline.Models.Count);
        Assert.All(baseline.Models, model =>
        {
            Assert.False(string.IsNullOrWhiteSpace(model.GetProperty("slug").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(model.GetProperty("base_instructions").GetString()));
        });
    }

    [Fact]
    public void CapturedFixtureBytesMustMatchRecordedOfficialSourceDigest()
    {
        var source = Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "Codex", "rust-v" + CodexCatalogTestFixtures.CapturedVersion);
        var scratch = Path.Combine(Path.GetTempPath(), "codex-fixture-integrity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            File.Copy(Path.Combine(source, "capture.json"), Path.Combine(scratch, "capture.json"));
            var bytes = File.ReadAllBytes(Path.Combine(source, "models.json"));
            File.WriteAllBytes(Path.Combine(scratch, "models.json"), [.. bytes, (byte)' ']);

            Assert.Throws<InvalidDataException>(() =>
                CodexCatalogTestFixtures.LoadFromDirectory(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public void ValidationErrorsDoNotEchoUntrustedCatalogIdentifiers()
    {
        const string canary = "untrusted-slug\r\nforged-log-line";
        var baseline = SyntheticBaseline($$"""
          {"models":[
            {"slug":"{{canary.Replace("\r", "\\r").Replace("\n", "\\n")}}","base_instructions":"one","context_window":100,"max_context_window":100,"auto_compact_token_limit":90,"supported_in_api":true,"visibility":"list"},
            {"slug":"{{canary.Replace("\r", "\\r").Replace("\n", "\\n")}}","base_instructions":"two","context_window":100,"max_context_window":100,"auto_compact_token_limit":90,"supported_in_api":true,"visibility":"list"}
          ]}
          """);

        var exception = Assert.Throws<InvalidDataException>(() =>
            CodexCatalogBaselineValidator.Validate(baseline));

        Assert.DoesNotContain(canary, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("forged-log-line", exception.Message, StringComparison.Ordinal);
        Assert.Contains("index 1", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidUpliftPreservesEveryCodexOwnedProperty()
    {
        var baseline = LoadBaseline();
        var before = Find(baseline.Models, "gpt-5.6-sol");
        var result = Project(baseline, [Live("gpt-5.6-sol", 1_050_000, 922_000, 128_000)]);
        var after = Find(result.Models, "gpt-5.6-sol");

        foreach (var property in before.EnumerateObject().Where(p => !BackendOwnedProperties.Contains(p.Name)))
        {
            Assert.True(after.TryGetProperty(property.Name, out var actual), $"Projection dropped Codex property '{property.Name}'.");
            Assert.True(JsonElement.DeepEquals(property.Value, actual), $"Projection changed Codex property '{property.Name}'.");
        }
    }

    [Fact]
    public void ExactThreeWayJoinEnablesOnlyBaselineRouteAndLiveResponsesMatches()
    {
        var baseline = LoadBaseline();
        var live = new[]
        {
            Live("gpt-5.6-sol", 1_050_000, 922_000, 128_000),
            Live("GPT-5.6-LUNA", 1_050_000, 922_000, 128_000), // active profile; wrong case is not exact
            Live("gpt-5.2", 1_050_000, 922_000, 128_000), // baseline + live, but no exact bridge profile
            Live("future-gpt", 1_050_000, 922_000, 128_000), // live-only: never synthesize
            Live("gpt-5.3-codex", 400_000, 272_000, 128_000), // route + live, but absent from this baseline
        };

        var result = Project(baseline, live);

        Assert.True(Find(result.Models, "gpt-5.6-sol").GetProperty("supported_in_api").GetBoolean());
        Assert.False(Find(result.Models, "gpt-5.6-luna").GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("hide", Find(result.Models, "gpt-5.6-luna").GetProperty("visibility").GetString());
        Assert.False(Find(result.Models, "gpt-5.2").GetProperty("supported_in_api").GetBoolean());
        Assert.DoesNotContain(result.Models, model => model.GetProperty("slug").GetString() == "future-gpt");
        Assert.DoesNotContain(result.Models, model => model.GetProperty("slug").GetString() == "gpt-5.3-codex");
    }

    [Fact]
    public void ReviewedGpt6ResourcesSupplementOlderBaselineAndUseLiveCopilotLimits()
    {
        var result = Project(
            LoadBaseline(),
            [
                Live("gpt-6-luna", 1_000_000, 872_000, 128_000),
                Live("gpt-6-sol", 1_000_000, 872_000, 128_000),
            ]);

        foreach (var slug in new[] { "gpt-6-luna", "gpt-6-sol" })
        {
            var model = Find(result.Models, slug);
            Assert.True(model.GetProperty("supported_in_api").GetBoolean());
            Assert.Equal("list", model.GetProperty("visibility").GetString());
            Assert.Equal("0.155.0", model.GetProperty("minimal_client_version").GetString());
            Assert.False(string.IsNullOrWhiteSpace(
                model.GetProperty("model_messages").GetProperty("instructions_template").GetString()));
            Assert.Equal(
                model.GetProperty("model_messages").GetProperty("instructions_template").GetString(),
                model.GetProperty("base_instructions").GetString());
            Assert.Equal(1_000_000, model.GetProperty("context_window").GetInt32());
            Assert.Equal(1_000_000, model.GetProperty("max_context_window").GetInt32());
            Assert.Equal(728_000, model.GetProperty("auto_compact_token_limit").GetInt32());
        }
    }

    [Fact]
    public void Gpt61SolAppearsInPickerWithCompleteInstructionsWhenClientBaselinePredatesIt()
    {
        var baseline = LoadBaseline();
        Assert.DoesNotContain(baseline.Models,
            model => model.GetProperty("slug").GetString() == "gpt-6.1-sol");

        var result = Project(baseline, [Live("gpt-6.1-sol", 1_050_000, 922_000, 128_000)]);
        var model = Assert.Single(result.Models,
            candidate => candidate.GetProperty("slug").GetString() == "gpt-6.1-sol");

        Assert.True(model.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("list", model.GetProperty("visibility").GetString());
        Assert.Equal("0.153.0", model.GetProperty("minimal_client_version").GetString());
        var official = CodexSupplementalCatalog.Load().Models.Single(
            candidate => candidate.GetProperty("slug").GetString() == "gpt-6.1-sol");
        Assert.Contains(official.GetProperty("supported_reasoning_levels").EnumerateArray(),
            level => level.GetProperty("effort").GetString() == "ultra");
        AssertGpt61PickerEfforts(model);
        Assert.Equal(1_050_000, model.GetProperty("context_window").GetInt32());
        Assert.Equal(1_050_000, model.GetProperty("max_context_window").GetInt32());
        Assert.Equal(778_000, model.GetProperty("auto_compact_token_limit").GetInt32());
        var template = model.GetProperty("model_messages").GetProperty("instructions_template").GetString();
        Assert.False(string.IsNullOrWhiteSpace(template));
        Assert.Equal(template, model.GetProperty("base_instructions").GetString());
    }

    [Theory]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-6-sol")]
    [InlineData("gpt-6.1-sol")]
    public void NewerBaselineResourceWinsAndSupplementDoesNotDuplicateItsSlug(string slug)
    {
        var baseline = LoadBaseline();
        var official = CodexSupplementalCatalog.Load().Models.Single(
            model => model.GetProperty("slug").GetString() == slug);
        var newer = ReplaceProperty(official, "description", "newer baseline owns this resource");
        var newerBaseline = baseline with { Models = [.. baseline.Models, newer] };

        var live = slug == "gpt-6.1-sol"
            ? Live(slug, 1_050_000, 922_000, 128_000)
            : Live(slug, 1_000_000, 872_000, 128_000);
        var result = Project(newerBaseline, [live]);
        var model = Assert.Single(result.Models,
            candidate => candidate.GetProperty("slug").GetString() == slug);

        Assert.Equal("newer baseline owns this resource", model.GetProperty("description").GetString());
        if (slug == "gpt-6.1-sol")
        {
            AssertGpt61PickerEfforts(model);
            Assert.Equal(1_050_000, model.GetProperty("context_window").GetInt32());
            Assert.Equal(778_000, model.GetProperty("auto_compact_token_limit").GetInt32());
        }
    }

    private static void AssertGpt61PickerEfforts(JsonElement model)
    {
        var offered = model.GetProperty("supported_reasoning_levels").EnumerateArray()
            .Select(level => level.GetProperty("effort").GetString()!)
            .ToArray();
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], offered);
        Assert.DoesNotContain("ultra", offered);
        Assert.Equal("low", model.GetProperty("default_reasoning_level").GetString());
    }

    // Official resources own instructions. The live shared window applies to
    // both supplements and newer same-slug baselines. Copilot rejects Ultra.
    [Theory]
    [InlineData("gpt-6.2-astra", false)]
    [InlineData("gpt-6.2-astra", true)]
    [InlineData("gpt-6.2-sol", false)]
    [InlineData("gpt-6.2-sol", true)]
    public void NovemberGpt62Picker_UsesOfficialResourcesAndOnlyLiveEfforts(
        string slug, bool newerBaseline)
    {
        var baseline = LoadBaseline();
        Assert.DoesNotContain(baseline.Models, row => row.GetProperty("slug").GetString() == slug);
        var official = CodexSupplementalCatalog.Load().Models.Single(
            row => row.GetProperty("slug").GetString() == slug);
        var source = newerBaseline
            ? ReplaceProperty(official, "description", "newer baseline owns GPT-6.2 metadata")
            : official;
        if (newerBaseline) baseline = baseline with { Models = [.. baseline.Models, source] };

        var result = Project(baseline, [Live(slug, 1_050_000, 1_050_000, 128_000)]);
        var model = Assert.Single(result.Models, row => row.GetProperty("slug").GetString() == slug);
        Assert.True(model.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("list", model.GetProperty("visibility").GetString());
        Assert.Equal("0.166.0", model.GetProperty("minimal_client_version").GetString());
        Assert.Equal(source.GetProperty("description").GetString(), model.GetProperty("description").GetString());
        AssertGpt61PickerEfforts(model);
        Assert.Contains(official.GetProperty("supported_reasoning_levels").EnumerateArray(),
            row => row.GetProperty("effort").GetString() == "ultra");
        Assert.Equal(1_050_000, model.GetProperty("context_window").GetInt32());
        Assert.Equal(1_050_000, model.GetProperty("max_context_window").GetInt32());
        Assert.Equal(892_000, model.GetProperty("auto_compact_token_limit").GetInt32());
        Assert.True(JsonElement.DeepEquals(source.GetProperty("model_messages"), model.GetProperty("model_messages")));
        if (!newerBaseline)
            Assert.Equal(official.GetProperty("model_messages").GetProperty("instructions_template").GetString(),
                model.GetProperty("base_instructions").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Astra63PickerUsesOfficialMetadataWithLiveCapabilities(bool newerBaseline)
    {
        const string slug = "gpt-6.3-astra";
        var baseline = LoadBaseline();
        Assert.DoesNotContain(baseline.Models, row => row.GetProperty("slug").GetString() == slug);
        var official = CodexSupplementalCatalog.Load().Models.Single(
            row => row.GetProperty("slug").GetString() == slug);
        var source = newerBaseline
            ? ReplaceProperty(official, "description", "newer Astra resource")
            : official;
        if (newerBaseline) baseline = baseline with { Models = [.. baseline.Models, source] };

        var projection = Project(baseline, [Live(slug, 1_050_000, 1_050_000, 128_000)]);
        var model = Assert.Single(projection.Models, row => row.GetProperty("slug").GetString() == slug);
        Assert.Equal("list", model.GetProperty("visibility").GetString());
        Assert.True(model.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("0.177.0", model.GetProperty("minimal_client_version").GetString());
        Assert.Equal(source.GetProperty("description").GetString(), model.GetProperty("description").GetString());
        Assert.True(JsonElement.DeepEquals(source.GetProperty("model_messages"), model.GetProperty("model_messages")));
        Assert.Equal(1_050_000, model.GetProperty("context_window").GetInt32());
        Assert.Equal(1_050_000, model.GetProperty("max_context_window").GetInt32());
        Assert.Equal(892_000, model.GetProperty("auto_compact_token_limit").GetInt32());
        Assert.Equal("low", model.GetProperty("default_reasoning_level").GetString());
        Assert.Equal(["low", "medium", "high", "xhigh", "max", "persistent"],
            model.GetProperty("supported_reasoning_levels").EnumerateArray()
                .Select(level => level.GetProperty("effort").GetString()!).ToArray());
        Assert.Contains(model.GetProperty("input_modalities").EnumerateArray(), input => input.GetString() == "audio");
        Assert.Empty(model.GetProperty("service_tiers").EnumerateArray());
        Assert.Empty(model.GetProperty("additional_speed_tiers").EnumerateArray());
    }

    [Theory]
    [InlineData("gpt-5.6-luna-utility")]
    [InlineData("mai-code-2")]
    public void NovemberExplicitIdModels_HaveNoInventedPickerEntry(string slug)
    {
        var result = Project(LoadBaseline(), [Live(slug, 1_050_000, 922_000, 128_000)]);
        Assert.DoesNotContain(result.Models, row => row.GetProperty("slug").GetString() == slug);
    }

    [Theory]
    [InlineData("gpt-5.4")]
    [InlineData("gpt-5.4-mini")]
    [InlineData("gpt-5.5")]
    [InlineData("gpt-5.6-terra")]
    public void NovemberRetiredIds_AreHiddenEvenWhenAnOldBaselineAndDiscoveryStillNameThem(string slug)
    {
        var result = Project(LoadBaseline(), [Live(slug, 1_050_000, 922_000, 128_000)]);
        var model = Assert.Single(result.Models, row => row.GetProperty("slug").GetString() == slug);
        Assert.False(model.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("hide", model.GetProperty("visibility").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Gpt61TerraPickerPreservesOfficialResourceAndFiltersRejectedUltra(bool newerBaseline)
    {
        // Contract: old clients get a complete official supplement; a same-slug
        // newer baseline wins. Both use Terra's shared 1M window without Ultra.
        const string slug = "gpt-6.1-terra";
        var baseline = LoadBaseline();
        Assert.DoesNotContain(baseline.Models, row => row.GetProperty("slug").GetString() == slug);
        var official = CodexSupplementalCatalog.Load().Models.Single(
            row => row.GetProperty("slug").GetString() == slug);
        var source = newerBaseline
            ? ReplaceProperty(official, "description", "newer baseline owns Terra metadata")
            : official;
        if (newerBaseline) baseline = baseline with { Models = [.. baseline.Models, source] };

        var result = Project(baseline, [Live(slug, 1_000_000, 1_000_000, 128_000)]);
        var model = Assert.Single(result.Models, row => row.GetProperty("slug").GetString() == slug);
        Assert.True(model.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("list", model.GetProperty("visibility").GetString());
        Assert.Equal("0.153.0", model.GetProperty("minimal_client_version").GetString());
        Assert.Equal(source.GetProperty("description").GetString(), model.GetProperty("description").GetString());
        AssertGpt61PickerEfforts(model);
        Assert.Contains(official.GetProperty("supported_reasoning_levels").EnumerateArray(),
            level => level.GetProperty("effort").GetString() == "ultra");
        Assert.Equal(1_000_000, model.GetProperty("context_window").GetInt32());
        Assert.Equal(1_000_000, model.GetProperty("max_context_window").GetInt32());
        Assert.Equal(850_000, model.GetProperty("auto_compact_token_limit").GetInt32());
        var template = source.GetProperty("model_messages").GetProperty("instructions_template").GetString();
        Assert.False(string.IsNullOrWhiteSpace(template));
        Assert.Equal(template, model.GetProperty("model_messages").GetProperty("instructions_template").GetString());
        if (!newerBaseline)
            Assert.Equal(template, model.GetProperty("base_instructions").GetString());
    }

    [Fact]
    public void SupplementalResourceValidationRejectsUnreviewedOrIncompleteContent()
    {
        const string unreviewed = """
          {"models":[{"slug":"gpt-future","base_instructions":"x","context_window":100,"max_context_window":100,"auto_compact_token_limit":90,"supported_in_api":true,"visibility":"list"}]}
          """;
        const string incomplete = """
          {"models":[
            {"slug":"gpt-6-luna","context_window":100,"max_context_window":100,"auto_compact_token_limit":90,"supported_in_api":true,"visibility":"list"},
            {"slug":"gpt-6-sol","base_instructions":"x","context_window":100,"max_context_window":100,"auto_compact_token_limit":90,"supported_in_api":true,"visibility":"list"}
          ]}
          """;

        Assert.Throws<InvalidDataException>(() => ParseSupplement(unreviewed));
        Assert.Throws<InvalidDataException>(() => ParseSupplement(incomplete));
    }

    [Fact]
    public void OneMillionClassLimitsReserveOneMaximumOutputAndSafetyMargin()
    {
        var result = Project(LoadBaseline(), [Live("gpt-5.6-sol", 1_050_000, 922_000, 128_000)]);
        var model = Find(result.Models, "gpt-5.6-sol");

        Assert.Equal(1_050_000, model.GetProperty("context_window").GetInt32());
        Assert.Equal(1_050_000, model.GetProperty("max_context_window").GetInt32());
        Assert.Equal(778_000, model.GetProperty("auto_compact_token_limit").GetInt32());
        Assert.True(model.GetProperty("auto_compact_token_limit").GetInt32() < 922_000);
    }

    [Fact]
    public void OutputGrowthGuardCanLowerThePromptPercentageThreshold()
    {
        var result = Project(LoadBaseline(), [Live("gpt-5.6-sol", 1_000_000, 800_000, 200_000)]);
        var model = Find(result.Models, "gpt-5.6-sol");

        Assert.Equal(584_000, model.GetProperty("auto_compact_token_limit").GetInt32());
        Assert.True(model.GetProperty("auto_compact_token_limit").GetInt32() < 800_000);
    }

    // Contract: a representable full-output reserve leaves room for the next
    // response to return as history. An unrepresentable reserve must preserve
    // the existing positive policy and model availability, not invalidate capacity.
    [Theory]
    [InlineData(1_050_000, 922_000, 128_000, 778_000)]
    [InlineData(1_050_000, 922_000, 128_001, 777_000)]
    [InlineData(1_050_000, 1_050_000, 128_000, 892_000)]
    [InlineData(256_000, 128_000, 256_000, 124_000)]
    [InlineData(1_000_000, 872_000, 128_000, 728_000)]
    [InlineData(400_000, 272_000, 128_000, 128_000)]
    [InlineData(264_000, 128_000, 64_000, 48_000)]
    [InlineData(256_000, 128_000, 128_000, 124_000)]
    [InlineData(300_000, 128_000, 150_000, 124_000)]
    [InlineData(100_000, 58_000, 41_001, 56_000)]
    [InlineData(100_000, 58_000, 41_000, 1_000)]
    [InlineData(1_100_000, 922_999, 128_000, 778_000)]
    [InlineData(1_000_000, 999_000, 1_000, 850_000)]
    [InlineData(2_000_000, 1_000_000, 1_000, 975_000)]
    [InlineData(int.MaxValue, int.MaxValue - 1, 1, 1_825_361_000)]
    public void CompactionPolicyReservesOutputWhereRepresentableAndKeepsExistingCeilings(
        int total, int prompt, int output, int expected)
    {
        var result = Project(LoadBaseline(), [Live("gpt-5.6-sol", total, prompt, output)]);
        var model = Find(result.Models, "gpt-5.6-sol");
        var compact = model.GetProperty("auto_compact_token_limit").GetInt32();

        Assert.True(model.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal(total, model.GetProperty("context_window").GetInt32());
        Assert.Equal(total, model.GetProperty("max_context_window").GetInt32());
        Assert.Equal(expected, compact);
        Assert.Equal(0, compact % 1_000);
        Assert.InRange(compact, 1, prompt - 1);
        if ((long)prompt - output - 16_000 >= 1_000)
            Assert.True((long)compact + output + 16_000 <= prompt,
                "Compaction must leave room for one maximum output and the policy margin.");
    }

    [Theory]
    [InlineData(null, 922000)]
    [InlineData(1050000, null)]
    [InlineData(0, 922000)]
    [InlineData(1050000, 0)]
    [InlineData(1050000, 1050001)]
    [InlineData(-1, 1)]
    public void MissingOrInconsistentLimitsNeverRaiseTheReviewedBaseline(int? total, int? prompt)
    {
        var baseline = LoadBaseline();
        var before = Find(baseline.Models, "gpt-5.6-sol");
        var result = Project(baseline, [Live("gpt-5.6-sol", total, prompt, 128_000)]);
        var after = Find(result.Models, "gpt-5.6-sol");

        Assert.True(JsonElement.DeepEquals(before.GetProperty("context_window"), after.GetProperty("context_window")));
        Assert.True(JsonElement.DeepEquals(before.GetProperty("max_context_window"), after.GetProperty("max_context_window")));
        Assert.True(JsonElement.DeepEquals(before.GetProperty("auto_compact_token_limit"), after.GetProperty("auto_compact_token_limit")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1_050_001)]
    public void MissingOrInconsistentOutputLimitNeverRaisesTheReviewedBaseline(int? output)
    {
        var baseline = LoadBaseline();
        var before = Find(baseline.Models, "gpt-5.6-sol");
        var result = Project(baseline, [Live("gpt-5.6-sol", 1_050_000, 922_000, output)]);
        var after = Find(result.Models, "gpt-5.6-sol");

        Assert.True(JsonElement.DeepEquals(
            before.GetProperty("context_window"), after.GetProperty("context_window")));
        Assert.True(JsonElement.DeepEquals(
            before.GetProperty("max_context_window"), after.GetProperty("max_context_window")));
        Assert.True(JsonElement.DeepEquals(
            before.GetProperty("auto_compact_token_limit"),
            after.GetProperty("auto_compact_token_limit")));
    }

    [Fact]
    public void UnvalidatedLiveOverlayKeepsReviewedSafeBaselineWithoutAdvertisingAnUplift()
    {
        var baseline = LoadBaseline();
        var projector = new CodexCatalogProjector(
            new CodexModelProfileCatalog(),
            new CopilotModelRegistry(),
            NullLogger<CodexCatalogProjector>.Instance);

        var result = projector.Project(
            Version(baseline.SourceVersion), baseline, [], liveOverlayValidated: false);
        var model = Find(result.Models, "gpt-5.6-sol");

        Assert.True(model.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal(372_000, model.GetProperty("context_window").GetInt32());
        Assert.Equal(JsonValueKind.Null, model.GetProperty("auto_compact_token_limit").ValueKind);
    }

    [Fact]
    public void BaselineValidatorRejectsIncompleteOrMismatchedSourceMetadata()
    {
        var baseline = LoadBaseline();
        var valid = baseline.CacheMetadata!;
        var corrupt = new[]
        {
            valid with { ClientVersion = "0.145.0" },
            valid with { SourceUrl = "https://example.invalid/models.json" },
            valid with { Sha256 = "not-a-digest" },
            valid with { FetchedAtUtc = default },
            valid with { ValidatedAtUtc = default },
        };

        Assert.All(corrupt, metadata => Assert.Throws<InvalidDataException>(
            () => CodexCatalogBaselineValidator.Validate(baseline with { CacheMetadata = metadata })));
    }

    [Fact]
    public void ReviewOverrideIsClearedWhenItsTargetIsNotEffective()
    {
        var baseline = SyntheticBaseline("""
          {"models":[
            {"slug":"reviewer","base_instructions":"review","context_window":100,"max_context_window":100,"auto_compact_token_limit":90,"supported_in_api":true,"visibility":"list","auto_review_model_override":"review-target"},
            {"slug":"review-target","base_instructions":"target","context_window":100,"max_context_window":100,"auto_compact_token_limit":90,"supported_in_api":true,"visibility":"list","auto_review_model_override":null}
          ]}
          """);
        var profiles = new CodexModelProfileCatalog([
            new CodexModelProfile { CanonicalId = "reviewer", AcceptedEfforts = ["low"], DefaultEffort = "low" },
            new CodexModelProfile { CanonicalId = "review-target", AcceptedEfforts = ["low"], DefaultEffort = "low" },
        ]);
        var projector = new CodexCatalogProjector(
            profiles, new AllResponsesRegistry(), NullLogger<CodexCatalogProjector>.Instance);

        var result = projector.Project(
            Version(baseline.SourceVersion),
            baseline,
            [Live("reviewer", 100, 90, 10)],
            liveOverlayValidated: true);

        Assert.Equal(JsonValueKind.Null, Find(result.Models, "reviewer").GetProperty("auto_review_model_override").ValueKind);
    }

    [Fact]
    public void StableEffectiveFactsProduceStableEtagAndChangedFactsProduceNewEtag()
    {
        var baseline = LoadBaseline();
        var one = Project(baseline, [Live("gpt-5.6-sol", 1_050_000, 922_000, 128_000)]);
        var same = Project(baseline, [Live("gpt-5.6-sol", 1_050_000, 922_000, 128_000)]);
        var changed = Project(baseline, [Live("gpt-5.6-sol", 1_000_000, 900_000, 100_000)]);

        Assert.Equal(one.ETag, same.ETag);
        Assert.NotEqual(one.ETag, changed.ETag);
        Assert.Matches("^\"[0-9a-f]{64}\"$", one.ETag);
    }

    [Fact]
    public void ProfileAndLiveMetadataCannotEnableAModelWithoutAnExactResponsesRoute()
    {
        var baseline = LoadBaseline();
        var projector = new CodexCatalogProjector(
            new CodexModelProfileCatalog(),
            new NonResponsesRegistry(),
            NullLogger<CodexCatalogProjector>.Instance);

        var result = projector.Project(
            Version(baseline.SourceVersion),
            baseline,
            [Live("gpt-5.6-sol", 1_050_000, 922_000, 128_000)],
            liveOverlayValidated: true);
        var model = Find(result.Models, "gpt-5.6-sol");

        Assert.False(model.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("hide", model.GetProperty("visibility").GetString());
    }

    [Fact]
    public void ResponsesRouteToUnprofiledSlugCannotEnableTheRequestedModel()
    {
        var baseline = LoadBaseline();
        var projector = new CodexCatalogProjector(
            new CodexModelProfileCatalog(),
            new AliasingResponsesRegistry(),
            NullLogger<CodexCatalogProjector>.Instance);

        var result = projector.Project(
            Version(baseline.SourceVersion),
            baseline,
            [Live("gpt-5.6-sol", 1_050_000, 922_000, 128_000)],
            liveOverlayValidated: true);
        var model = Find(result.Models, "gpt-5.6-sol");

        Assert.False(model.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("hide", model.GetProperty("visibility").GetString());
    }

    [Fact]
    public void ExactAliasedResponsesTargetKeepsSourceInstructionsAndUsesTargetLimits()
    {
        var baseline = LoadBaseline();
        var source = Find(baseline.Models, "gpt-5.6-sol");
        var profiles = new CodexModelProfileCatalog([
            new CodexModelProfile
            {
                CanonicalId = "gpt-5.6-sol",
                AcceptedEfforts = ["none", "low", "medium", "high", "xhigh", "max"],
                DefaultEffort = "xhigh",
            },
            new CodexModelProfile
            {
                CanonicalId = "gpt-6-astra",
                AcceptedEfforts = ["low", "medium", "high", "xhigh", "max"],
                DefaultEffort = "low",
            },
        ]);
        var projector = new CodexCatalogProjector(
            profiles,
            new ExactAliasRegistry("gpt-5.6-sol", "gpt-6-astra"),
            NullLogger<CodexCatalogProjector>.Instance);

        var result = projector.Project(
            Version(baseline.SourceVersion),
            baseline,
            [Live("gpt-6-astra", 1_000_000, 872_000, 128_000)],
            liveOverlayValidated: true);
        var alias = Find(result.Models, "gpt-5.6-sol");

        Assert.True(alias.GetProperty("supported_in_api").GetBoolean());
        Assert.True(JsonElement.DeepEquals(
            source.GetProperty("base_instructions"), alias.GetProperty("base_instructions")));
        Assert.Equal(1_000_000, alias.GetProperty("context_window").GetInt32());
        Assert.Equal(1_000_000, alias.GetProperty("max_context_window").GetInt32());
        Assert.Equal(728_000, alias.GetProperty("auto_compact_token_limit").GetInt32());
    }

    [Theory]
    [InlineData(1_000_000, 872_000, 728_000)]
    [InlineData(1_050_000, 1_050_000, 892_000)]
    public void ConfiguredModelLocationProjectsResolvedAstraLimitsUnderGpt56Slug(
        int total, int prompt, int compact)
    {
        var projector = ConfiguredAstraProjector();

        var result = projector.Project(
            Version("0.144.1"),
            LoadBaseline(),
            [Live("gpt-6-astra", total, prompt, 128_000)],
            liveOverlayValidated: true);
        var alias = Find(result.Models, "gpt-5.6-sol");

        Assert.True(alias.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal(total, alias.GetProperty("context_window").GetInt32());
        Assert.Equal(total, alias.GetProperty("max_context_window").GetInt32());
        Assert.Equal(compact, alias.GetProperty("auto_compact_token_limit").GetInt32());
    }

    [Fact]
    public void ConfiguredModelLocationHidesAliasWhenValidatedAstraIsAbsent()
    {
        var result = ConfiguredAstraProjector().Project(
            Version("0.144.1"),
            LoadBaseline(),
            [Live("gpt-5.6-sol", 1_050_000, 922_000, 128_000)],
            liveOverlayValidated: true);
        var alias = Find(result.Models, "gpt-5.6-sol");

        Assert.False(alias.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("hide", alias.GetProperty("visibility").GetString());
    }

    [Fact]
    public void CrossModelAliasWithUnmappableTargetLimitsIsHidden()
    {
        var result = ConfiguredAstraProjector().Project(
            Version("0.144.1"),
            LoadBaseline(),
            [Live("gpt-6-astra", 1_000_000, null, 128_000)],
            liveOverlayValidated: true);
        var alias = Find(result.Models, "gpt-5.6-sol");

        Assert.False(alias.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("hide", alias.GetProperty("visibility").GetString());
    }

    [Fact]
    public void ConfiguredModelLocationKeepsReviewedBaselineWhenOverlayIsUnavailable()
    {
        var result = ConfiguredAstraProjector().Project(
            Version("0.144.1"), LoadBaseline(), [], liveOverlayValidated: false);
        var alias = Find(result.Models, "gpt-5.6-sol");

        Assert.True(alias.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal(372_000, alias.GetProperty("context_window").GetInt32());
    }

    [Fact]
    public void EarlierRequestDependentRouteHidesAliasInsteadOfAdvertisingLaterFallbackLimits()
    {
        var routes = new RoutesConfig
        {
            Locations =
            [
                new RouteLocation
                {
                    When = new MatchExpression { Model = "gpt-5.6-sol", Effort = "low" },
                    Use = new LocationUse { Model = "mai-code-1.1-flash" },
                },
                new RouteLocation
                {
                    When = new MatchExpression { Model = "gpt-5.6-sol" },
                    Use = new LocationUse { Model = "gpt-6-astra" },
                },
            ],
        };
        var result = ConfiguredProjector(routes).Project(
            Version("0.144.1"),
            LoadBaseline(),
            [
                Live("mai-code-1.1-flash", 264_000, 128_000, 64_000),
                Live("gpt-6-astra", 1_000_000, 872_000, 128_000),
            ],
            liveOverlayValidated: true);
        var alias = Find(result.Models, "gpt-5.6-sol");

        Assert.False(alias.GetProperty("supported_in_api").GetBoolean());
        Assert.Equal("hide", alias.GetProperty("visibility").GetString());
    }

    private static CodexCatalogBaseline LoadBaseline() => CodexCatalogTestFixtures.LoadCapturedBaseline();

    private static CodexCatalogProjector ConfiguredAstraProjector()
    {
        var routes = new RoutesConfig
        {
            Locations =
            [
                new RouteLocation
                {
                    When = new MatchExpression { Model = "gpt-5.6-sol" },
                    Use = new LocationUse { Model = "gpt-6-astra" },
                },
            ],
        };
        return ConfiguredProjector(routes);
    }

    private static CodexCatalogProjector ConfiguredProjector(RoutesConfig routes)
    {
        return new CodexCatalogProjector(
            new CodexModelProfileCatalog(),
            new CopilotModelRegistry(),
            Options.Create(routes),
            NullLogger<CodexCatalogProjector>.Instance);
    }

    private static CodexCatalogProjection Project(CodexCatalogBaseline baseline, IReadOnlyList<CopilotModel> live) =>
        new CodexCatalogProjector(
            new CodexModelProfileCatalog(),
            new CopilotModelRegistry(),
            NullLogger<CodexCatalogProjector>.Instance)
            .Project(Version(baseline.SourceVersion), baseline, live, liveOverlayValidated: true);

    private static CodexClientVersion Version(string value)
    {
        Assert.True(CodexClientVersion.TryParse(value, out var version));
        return version;
    }

    private static CodexCatalogBaseline SyntheticBaseline(string json) =>
        CodexCatalogBaseline.Parse(System.Text.Encoding.UTF8.GetBytes(json), new CodexCatalogCacheMetadata
        {
            SchemaVersion = 1,
            ClientVersion = "0.144.1",
            SourceUrl = "https://raw.githubusercontent.com/openai/codex/rust-v0.144.1/codex-rs/models-manager/models.json",
            Sha256 = new string('b', 64),
            FetchedAtUtc = DateTimeOffset.Parse("2026-08-01T00:00:00Z"),
            ValidatedAtUtc = DateTimeOffset.Parse("2026-08-01T00:00:00Z"),
        });

    private static JsonElement Find(IReadOnlyList<JsonElement> models, string slug) =>
        models.Single(model => model.GetProperty("slug").GetString() == slug);

    private static CodexSupplementalCatalog ParseSupplement(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return CodexSupplementalCatalog.Parse(bytes, digest);
    }

    private static JsonElement ReplaceProperty(JsonElement source, string name, string value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in source.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (property.NameEquals(name)) writer.WriteStringValue(value);
                else property.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private static CopilotModel Live(string id, int? total, int? prompt, int? output) => new()
    {
        Id = id,
        SupportedEndpoints = ["/responses"],
        Capabilities = new CopilotModelCapabilities
        {
            Limits = new CopilotModelLimits
            {
                MaxContextWindowTokens = total,
                MaxPromptTokens = prompt,
                MaxOutputTokens = output,
            },
        },
    };

    private sealed class AllResponsesRegistry : IModelRegistry
    {
        public RouteTarget Resolve(string requestedModelId) =>
            new(BackendVendor.CopilotResponses, "/responses", requestedModelId);
    }

    private sealed class NonResponsesRegistry : IModelRegistry
    {
        public RouteTarget Resolve(string requestedModelId) =>
            new(BackendVendor.CopilotOpenAi, "/chat/completions", requestedModelId);
    }

    private sealed class AliasingResponsesRegistry : IModelRegistry
    {
        public RouteTarget Resolve(string requestedModelId) =>
            new(BackendVendor.CopilotResponses, "/responses", "different-model");
    }

    private sealed class ExactAliasRegistry(string source, string target) : IModelRegistry
    {
        public RouteTarget Resolve(string requestedModelId) =>
            new(
                BackendVendor.CopilotResponses,
                "/responses",
                string.Equals(requestedModelId, source, StringComparison.Ordinal) ? target : requestedModelId);
    }
}
