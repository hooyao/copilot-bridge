using System.Text.Json.Nodes;
using CopilotBridge.Cli.Endpoints.Pi;
using CopilotBridge.Cli.Hosting.ClientConfig;
using CopilotBridge.Cli.Models.Copilot;
using Xunit;

namespace CopilotBridge.UnitTests;

[Collection(ClientConfigCollection.Name)]
public sealed class PiConfiguratorTests
{
    private static readonly BridgeConnection Connection = new(18765);

    [Fact]
    public async Task Fresh_install_registers_a_live_provider_without_writing_a_catalog()
    {
        const string key = "PI_CODING_AGENT_DIR";
        var old = Environment.GetEnvironmentVariable(key);
        var agent = Directory.CreateTempSubdirectory("pi-agent-");
        try
        {
            Environment.SetEnvironmentVariable(key, agent.FullName);
            using var http = new HttpClient(new CatalogHandler());
            var configurator = new PiConfigurator(http);
            var plan = await configurator.PlanAsync(Connection, ConfigScope.Global, default);
            Assert.Empty(agent.GetFileSystemInfos());
            configurator.Apply(plan);
            Assert.False(File.Exists(Path.Combine(agent.FullName, "models.json")));
            var extension = File.ReadAllText(Path.Combine(agent.FullName, "extensions", "copilot-bridge.ts"));
            Assert.Contains("http://localhost:18765/pi/models", extension);
            Assert.Contains("refreshModels", extension);
            Assert.False(configurator.Read(Connection, ConfigScope.Global).Drifted);
            var preferencePath = Path.Combine(agent.FullName, "settings.json");
            var configuredPreference = File.ReadAllText(preferencePath);
            File.WriteAllText(preferencePath, """{"defaultProvider":"user-choice","defaultModel":"user-model"}""");
            var changedDefault = configurator.Read(Connection, ConfigScope.Global);
            Assert.False(changedDefault.Drifted);
            Assert.Contains("Saved default: user-choice/user-model", changedDefault.Details);
            File.WriteAllText(preferencePath, configuredPreference);
            File.WriteAllText(plan.TargetPath, extension.ReplaceLineEndings("\r\n"));
            Assert.False(configurator.Read(Connection, ConfigScope.Global).Drifted);
            Assert.NotNull(await configurator.PlanAsync(Connection, ConfigScope.Global, default));
            File.WriteAllText(plan.TargetPath, extension);
            Assert.True(configurator.Read(new(18766), ConfigScope.Global).Drifted);
            var catalog = Path.Combine(agent.FullName, "models.json");
            const string original = """{"providers":{"unrelated":{"apiKey":"private-control"}}}""";
            File.WriteAllText(catalog, original);
            Assert.True((await configurator.PlanAsync(Connection, ConfigScope.Global, default)).IsNoOp);
            var update = await configurator.PlanAsync(new(18766), ConfigScope.Global, default);
            configurator.Apply(update);
            Assert.Equal(extension, File.ReadAllText(plan.TargetPath + ".bak"));
            Assert.Equal(original, File.ReadAllText(catalog));
            Assert.False(File.Exists(catalog + ".bak"));

            File.WriteAllText(plan.TargetPath, "user extension");
            await Assert.ThrowsAsync<ClientConfigException>(() =>
                configurator.PlanAsync(Connection, ConfigScope.Global, default));
            Assert.Equal("user extension", File.ReadAllText(plan.TargetPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, old);
            agent.Delete(true);
        }
    }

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
            var state = new PiConfigurator().Read(Connection, ConfigScope.Global);
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.Equal(Path.GetFullPath(Path.Combine(profile, relative, "extensions", "copilot-bridge.ts")), state.TargetPath);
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
        var catalog = PiModelsEndpoint.BuildModels(Connection, discovered);
        Assert.Collection(catalog,
            model => AssertModel(model!, "claude-opus-5.5", "anthropic-messages", "/claude", allowsImage: true),
            model => AssertModel(model!, "claude-sonnet-4.6", "anthropic-messages", "/claude", allowsImage: true),
            model => AssertModel(model!, "gemini-4-neon", "google-generative-ai", "/gemini/v1beta", allowsImage: false),
            model => AssertModel(model!, "gpt-6.2-sol", "openai-responses", "/openai", allowsImage: true),
            model => AssertModel(model!, "mai-code-2", "openai-responses", "/openai", allowsImage: true));
        Assert.True(JsonNode.DeepEquals(catalog, PiModelsEndpoint.BuildModels(Connection, discovered.Reverse().ToArray())));
    }

    [Fact]
    public void Additional_account_models_use_verified_routes_and_exclude_disabled_or_unknown_ids()
    {
        var models = PiModelsEndpoint.BuildModels(Connection, [
            Model("gemini-4-carbon", "/interactions"),
            Model("gemini-4-hydrogen", "/interactions"),
            Model("gemini-4-unverified", "/interactions"),
            Model("gemini-4-neon", "/interactions") with { Policy = new CopilotModelPolicy { State = "disabled" } },
            Model("grok-4.7", "/responses"),
            Model("gpt-4.1-2025-04-14", "") with { SupportedEndpoints = null },
            Model("gpt-4o", "/responses"),
            Model("gpt-unknown", "") with { SupportedEndpoints = null },
        ]);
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

    // A selectable level must be sent unchanged on the model's native route.
    // Missing keys would let Pi enable unsupported levels by default.
    [Theory]
    [InlineData("gemini-4-neon", "/interactions", "low,medium,high,xhigh")]
    [InlineData("gemini-4-hydrogen", "/interactions", "low,medium,high,xhigh")]
    [InlineData("gemini-4-carbon", "/interactions", "low,medium,high")]
    [InlineData("mai-code-2.1", "/responses", "off,low,medium,high,xhigh,max")]
    [InlineData("mai-code-2-flash", "/responses", "minimal,low,medium,high,xhigh,max")]
    public void Picker_offers_exact_native_efforts(string id, string endpoint, string levels)
    {
        var entry = Assert.Single(PiModelsEndpoint.BuildModels(Connection, [Model(id, endpoint)]))!;
        Assert.Equal(id, entry["id"]!.GetValue<string>());
        Assert.Equal(endpoint == "/interactions" ? "google-generative-ai" : "openai-responses",
            entry["api"]!.GetValue<string>());
        var map = entry["thinkingLevelMap"]!.AsObject();
        var supported = levels.Split(',');
        foreach (var level in new[] { "off", "minimal", "low", "medium", "high", "xhigh", "max" })
        {
            Assert.True(map.ContainsKey(level), level);
            var expected = supported.Contains(level) ? (level == "off" ? "none" : level) : null;
            Assert.Equal(expected, map[level]?.GetValue<string>());
        }
    }

    [Fact]
    public void Neon_uses_chat_when_the_account_only_advertises_chat_and_prefers_native_when_available()
    {
        var chat = Model("gemini-4-neon", "/chat/completions");
        var entry = Assert.Single(PiModelsEndpoint.BuildModels(Connection, [chat]))!;
        AssertModel(entry, chat.Id, "openai-completions", "/openai", allowsImage: true);
        Assert.True(entry["compat"]!["supportsReasoningEffort"]!.GetValue<bool>());
        Assert.Equal("max_tokens", entry["compat"]!["maxTokensField"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"off":null,"minimal":null,"low":"low","medium":"medium","high":"high","xhigh":"xhigh","max":null}
            """), entry["thinkingLevelMap"]));

        var both = chat with { SupportedEndpoints = ["/chat/completions", "/interactions"] };
        var native = Assert.Single(PiModelsEndpoint.BuildModels(Connection, [both]))!;
        AssertModel(native, chat.Id, "google-generative-ai", "/gemini/v1beta", allowsImage: false);
        var split = Assert.Single(PiModelsEndpoint.BuildModels(Connection, [chat, Model(chat.Id, "/interactions")]));
        Assert.True(JsonNode.DeepEquals(native, split));
    }

    [Fact]
    public void Hidden_or_ineligible_models_are_not_picker_choices()
    {
        var catalog = PiModelsEndpoint.BuildModels(Connection, [
            Model("gpt-3.5-turbo", "/chat/completions") with { ModelPickerEnabled = false },
            Model("gpt-4.1", "") with { SupportedEndpoints = null, ModelPickerEnabled = false },
            Model("gpt-5.4-nano", "/responses") with { ModelPickerEnabled = false },
            Model("gpt-6.2-sol", "/responses") with { Capabilities = null },
            Model("gpt-6.2-sol", "/responses") with
            {
                Capabilities = new CopilotModelCapabilities
                {
                    Type = "embeddings",
                    Limits = new CopilotModelLimits { MaxContextWindowTokens = 100_000, MaxOutputTokens = 16_384 },
                },
            },
            Model("gemini-4-neon", "/chat/completions") with { ModelPickerEnabled = false },
            Model("gemini-4-neon", "/chat/completions") with { Policy = new CopilotModelPolicy { State = "disabled" } },
            Model("gemini-4-neon", "/responses"),
            Model("gemini-4-unknown", "/chat/completions"),
        ]);
        Assert.Empty(catalog);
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

    private static CopilotModel Model(string id, string endpoint) => new()
    {
        Id = id,
        ModelPickerEnabled = true,
        Name = "Display " + id,
        SupportedEndpoints = [endpoint],
        Capabilities = new CopilotModelCapabilities
        {
            Limits = new CopilotModelLimits { MaxContextWindowTokens = 100_000, MaxOutputTokens = 16_384 },
            Supports = new CopilotModelSupports { Vision = true, Streaming = true, ToolCalls = true },
        },
    };

    private sealed class CatalogHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"models\":[{\"id\":\"gpt-6.3-astra\",\"api\":\"openai-responses\",\"baseUrl\":\""
                    + request.RequestUri!.GetLeftPart(UriPartial.Authority) + "/openai\"}]}"),
            });
        }
    }
}
