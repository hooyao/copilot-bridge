using System.Text.Json.Nodes;
using CopilotBridge.Cli.Hosting.ClientConfig;
using CopilotBridge.Cli.Models.Copilot;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CopilotBridge.UnitTests;

[Collection(ClientConfigCollection.Name)]
public sealed class PiConfiguratorTests
{
    private static readonly BridgeConnection Connection = new(18765);

    [Theory]
    [InlineData("~", "")]
    [InlineData("~/.pi/work", ".pi/work")]
    public void Status_resolves_the_same_home_relative_agent_directory_as_Pi(string agentDir, string relative)
    {
        const string key = "PI_CODING_AGENT_DIR";
        var old = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, agentDir);
            var state = new PiConfigurator(new ConfigurationBuilder().Build()).Read(Connection, ConfigScope.Global);
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.Equal(Path.GetFullPath(Path.Combine(profile, relative, "models.json")), state.TargetPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, old);
        }
    }

    [Fact]
    public void One_provider_selects_each_discovered_model_on_its_native_route()
    {
        var discovered = new[]
        {
            Model("gemini-4-neon", "/interactions"),
            Model("gpt-6.2-sol", "/responses"),
            Model("claude-opus-5.5", "/v1/messages"),
            Model("claude-opus-5.5", "/v1/messages"),
            Model("claude-sonnet-4.6", "/v1/messages") with
            {
                Capabilities = new CopilotModelCapabilities
                {
                    Limits = new CopilotModelLimits { MaxContextWindowTokens = 100_000, MaxOutputTokens = 16_384 },
                    Supports = new CopilotModelSupports { Vision = true, ReasoningEffort = ["low", "high"] },
                },
            },
            Model("claude-opus-5.5", "/chat/completions"),
            Model("gpt-image-2.5-flare", "/images/generations"),
            Model("mai-code-2", "/responses"),
            Model("gpt-6.2-astra", "/chat/completions"),
            Model("gpt-6.2-sol", "/responses") with
            {
                Policy = new CopilotModelPolicy { State = "disabled" },
            },
        };
        const string original = """{"providers":{"another":{"apiKey":"unrelated-key"}}}""";
        var plan = Plan(original, discovered);
        var doc = JsonNode.Parse(plan.NewContent)!;
        var providers = doc["providers"]!;
        Assert.Equal("unrelated-key", providers["another"]!["apiKey"]!.GetValue<string>());
        Assert.DoesNotContain("unrelated-key", string.Join(" ", plan.Summary));

        var catalog = providers["copilot-bridge"]!["models"]!.AsArray();
        Assert.Collection(catalog,
            model => AssertModel(model!, "claude-opus-5.5", "anthropic-messages", "/claude", allowsImage: true),
            model => AssertModel(model!, "claude-sonnet-4.6", "anthropic-messages", "/claude", allowsImage: true),
            model => AssertModel(model!, "gemini-4-neon", "google-generative-ai", "/gemini/v1beta", allowsImage: false),
            model => AssertModel(model!, "gpt-6.2-sol", "openai-responses", "/openai", allowsImage: true),
            model => AssertModel(model!, "mai-code-2", "openai-responses", "/openai", allowsImage: true));
        Assert.True(Plan(plan.NewContent, discovered.Reverse().ToArray()).IsNoOp);
    }

    [Fact]
    public void Additional_account_models_use_verified_routes_and_exclude_disabled_or_unknown_ids()
    {
        var plan = Plan("{}", [
            Model("gemini-4-carbon", "/interactions"),
            Model("gemini-4-hydrogen", "/interactions"),
            Model("gemini-4-unverified", "/interactions"),
            Model("gemini-4-neon", "/interactions") with { Policy = new CopilotModelPolicy { State = "disabled" } },
            Model("grok-4.7", "/responses"),
            Model("gpt-4.1-2025-04-14", "") with { SupportedEndpoints = null },
            Model("gpt-4o", "/responses"),
            Model("gpt-unknown", "") with { SupportedEndpoints = null },
        ]);
        var models = JsonNode.Parse(plan.NewContent)!["providers"]!["copilot-bridge"]!["models"]!.AsArray();
        Assert.Collection(models,
            model => AssertModel(model!, "gemini-4-carbon", "google-generative-ai", "/gemini/v1beta", false),
            model => AssertModel(model!, "gemini-4-hydrogen", "google-generative-ai", "/gemini/v1beta", false),
            model =>
            {
                Assert.Equal("gpt-4.1-2025-04-14", model!["id"]!.GetValue<string>());
                Assert.Equal("openai-completions", model["api"]!.GetValue<string>());
                Assert.False(model["reasoning"]!.GetValue<bool>());
            },
            model => AssertModel(model!, "grok-4.7", "openai-responses", "/openai", true));
        Assert.Null(models[0]!["thinkingLevelMap"]!["xhigh"]);
        Assert.Equal("max", models[3]!["thinkingLevelMap"]!["max"]!.GetValue<string>());
    }

    [Fact]
    public void Migrates_the_documented_legacy_provider_but_preserves_other_models_json_fields()
    {
        const string original = """
            {
              "$schema": "https://pi.dev/schemas/models.schema.json",
              "providers": {
                "copilot-bridge-neon": {
                  "baseUrl": "http://localhost:8765/pi/v1",
                  "api": "openai-completions",
                  "apiKey": "copilot-bridge-local",
                  "models": [{"id":"gemini-4-neon"}]
                }
              }
            }
            """;
        var plan = Plan(original, [Model("gemini-4-neon", "/interactions")]);
        var root = JsonNode.Parse(plan.NewContent)!;
        Assert.NotNull(root["$schema"]);
        Assert.Null(root["providers"]!["copilot-bridge-neon"]);
        Assert.NotNull(root["providers"]!["copilot-bridge"]);
        Assert.Contains("gemini-4-neon", string.Join(" ", plan.Summary));
    }

    [Fact]
    public void A_catalog_without_usable_models_cannot_replace_existing_configuration()
    {
        const string original = """{"providers":{"copilot-bridge":{"name":"Existing catalog"}}}""";
        Assert.Throws<ClientConfigException>(() => Plan(original, [
            Model("gemini-4-neon", "/chat/completions"),
            Model("gpt-6.2-sol", "/responses") with { Capabilities = null },
        ]));
    }

    private static void AssertModel(JsonNode entry, string id, string api, string path, bool allowsImage)
    {
        Assert.Equal(id, entry["id"]!.GetValue<string>());
        Assert.Equal("Display " + id, entry["name"]!.GetValue<string>());
        Assert.Equal(api, entry["api"]!.GetValue<string>());
        Assert.Equal("http://localhost:18765" + path, entry["baseUrl"]!.GetValue<string>());
        Assert.Equal(100_000, entry["contextWindow"]!.GetValue<int>());
        Assert.Equal(16_384, entry["maxTokens"]!.GetValue<int>());
        Assert.Equal(allowsImage ? new[] { "text", "image" } : ["text"],
            entry["input"]!.AsArray().Select(part => part!.GetValue<string>()));
        Assert.Equal("low", entry["thinkingLevelMap"]!["low"]!.GetValue<string>());
    }

    private static ConfigPlan Plan(string original, IReadOnlyList<CopilotModel> models) =>
        PiConfigurator.BuildPlan(Connection, ConfigScope.Global, "models.json", original,
            JsonNode.Parse(original)!.AsObject(), models);

    private static CopilotModel Model(string id, string endpoint) => new()
    {
        Id = id,
        Name = "Display " + id,
        SupportedEndpoints = [endpoint],
        Capabilities = new CopilotModelCapabilities
        {
            Limits = new CopilotModelLimits { MaxContextWindowTokens = 100_000, MaxOutputTokens = 16_384 },
            Supports = new CopilotModelSupports { Vision = true, Streaming = true, ToolCalls = true },
        },
    };
}
