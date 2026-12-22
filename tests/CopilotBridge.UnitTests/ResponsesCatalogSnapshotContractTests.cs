using System.Text.Json.Nodes;
using CopilotBridge.Cli.Pipeline.Routing;
using Xunit;

namespace CopilotBridge.UnitTests;

/// <summary>
/// CI-safe B3 guard for the committed Responses backend facts. The live
/// Playground sweep writes this snapshot; this test ensures every rewrite-driving
/// fact remains connected to the shipping catalog on every pull request.
/// </summary>
public sealed class ResponsesCatalogSnapshotContractTests
{
    [Fact]
    public void CommittedResponsesSnapshotMatchesShippingCatalog()
    {
        var snapshot = JsonNode.Parse(File.ReadAllText(SnapshotPath()))?.AsObject()
            ?? throw new InvalidDataException("Responses contract snapshot is not a JSON object.");
        var models = Assert.IsType<JsonObject>(snapshot["models"]);
        var catalog = new CodexModelProfileCatalog();

        Assert.Equal(
            catalog.KnownIds.Order(StringComparer.Ordinal),
            models.Select(entry => entry.Key).Order(StringComparer.Ordinal));

        foreach (var model in catalog.KnownIds)
        {
            var profile = Assert.IsType<CodexModelProfile>(catalog.Get(model));
            var facts = Assert.IsType<JsonObject>(models[model]);
            var effort = Assert.IsType<JsonObject>(facts["effort"]);
            var accepted = Assert.IsType<JsonArray>(effort["accepted"])
                .Select(value => value!.GetValue<string>())
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(profile.AcceptedEfforts.Order(StringComparer.Ordinal), accepted);
            if (accepted.Contains("minimal", StringComparer.Ordinal))
            {
                Assert.Equal(
                    profile.RejectsMinimalWithWebSearch,
                    facts["minimal_with_web_search_rejected"]?.GetValue<bool>());
                var acceptedLowWithSearch = facts["low_with_web_search_accepted"]?.GetValue<bool>();
                Assert.NotNull(acceptedLowWithSearch);
                if (profile.RejectsMinimalWithWebSearch)
                {
                    Assert.Contains("low", accepted);
                    Assert.True(acceptedLowWithSearch);
                }
            }
            else
                Assert.False(profile.RejectsMinimalWithWebSearch);

            var fieldsRejected = Strings(facts, "fields_rejected");
            Assert.Equal(
                CodexModelProfileCatalog.StripsServiceTier,
                fieldsRejected.Contains("service_tier"));
            Assert.Equal(
                CodexModelProfileCatalog.StripsStoreTrue,
                fieldsRejected.Contains("store_true"));

            var toolsRejected = Strings(facts, "tools_rejected");
            Assert.Equal(
                CodexModelProfileCatalog.DropsImageGenerationTool,
                toolsRejected.Contains("image_generation"));
            Assert.Equal(profile.RejectsCustomTools, toolsRejected.Contains("custom_apply_patch"));
            if (model == "mai-code-2.1")
            {
                // A single correct answer cannot establish reliable tool vision.
                Assert.True(facts["accepts_multimodal_function_output"]?.GetValue<bool>());
                Assert.Equal("unreliable", facts["multimodal_function_output_reliability"]?.GetValue<string>());
                Assert.False(facts.ContainsKey("supports_multimodal_function_output"));
                Assert.False(profile.SupportsMultimodalFunctionOutput);
            }
            else
            {
                Assert.Equal(
                    profile.SupportsMultimodalFunctionOutput,
                    facts["supports_multimodal_function_output"]?.GetValue<bool>());
            }
        }
    }

    private static HashSet<string> Strings(JsonObject facts, string name) =>
        Assert.IsType<JsonArray>(facts[name])
            .Select(value => value!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);

    private static string SnapshotPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(
                dir.FullName, "docs", "copilot-responses-contract-snapshot.json");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(
            "Could not locate docs/copilot-responses-contract-snapshot.json.");
    }
}
