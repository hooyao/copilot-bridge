using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Auth;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Hosting.Options;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Copilot;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace CopilotBridge.Cli.Hosting.ClientConfig;

internal sealed class PiConfigurator(IConfiguration configuration) : IClientConfigurator
{
    private const string ProviderId = "copilot-bridge";
    private const string LegacyProviderId = "copilot-bridge-neon";
    private const string LocalKey = "copilot-bridge-local";
    private static readonly string[] ThinkingLevels = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];
    private static readonly JsonSerializerOptions WriteOptions = new(JsonContext.Default.Options)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ClientId => "pi";
    public IReadOnlyList<ConfigScope> SupportedScopes { get; } = [ConfigScope.Global];

    public async Task<ConfigPlan> PlanAsync(BridgeConnection connection, ConfigScope scope, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var factory = new SingleClientHttpClientFactory(http);
        using var auth = new AuthService(factory, onDeviceCodeIssued: null, configuration);
        if (!auth.IsAuthenticated)
            throw new ClientConfigException("Run copilot-bridge auth login before configuring Pi.");
        var copilot = new CopilotClient(factory, auth, new CopilotHeaderFactory(),
            OptionsFactory.Create(new UpstreamRetryOptions()), OptionsFactory.Create(new UpstreamTimeoutOptions()),
            NullLogger<CopilotClient>.Instance);
        var catalog = await copilot.GetModelsAsync(ct);
        var path = ConfigPath();
        var original = File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
        var root = Parse(original);
        return BuildPlan(connection, scope, path, original, root, catalog.Data);
    }

    internal static ConfigPlan BuildPlan(BridgeConnection connection, ConfigScope scope, string path,
        string? original, JsonObject root, IReadOnlyList<CopilotModel> discovered)
    {
        var models = BuildModels(connection, discovered);
        if (models.Count == 0)
            throw new ClientConfigException("Copilot returned no usable Pi models for this bridge version.");
        var providers = ReadProviders(root);
        if (providers is null)
        {
            providers = new JsonObject();
            root["providers"] = providers;
        }

        var replacement = new JsonObject
        {
            ["name"] = "Copilot Bridge",
            ["baseUrl"] = connection.CodexBaseUrl,
            ["apiKey"] = LocalKey,
            ["models"] = models,
        };
        var migrate = IsLegacyProvider(providers[LegacyProviderId]);
        var unchanged = JsonNode.DeepEquals(providers[ProviderId], replacement) && !migrate;
        providers[ProviderId] = replacement;
        if (migrate) providers.Remove(LegacyProviderId);
        var summary = new List<string> { $"Copilot Bridge provider: {models.Count} models" };
        foreach (var model in models)
            summary.Add($"{model!["id"]!.GetValue<string>()} via {model["api"]!.GetValue<string>()}");
        return new ConfigPlan("pi", scope, path,
            unchanged ? original! : root.ToJsonString(WriteOptions) + "\n", original, summary);
    }

    private static JsonArray BuildModels(BridgeConnection connection, IReadOnlyList<CopilotModel> discovered)
    {
        var registry = new CopilotModelRegistry();
        var responses = new CodexModelProfileCatalog();
        var messages = new ModelProfileCatalog();
        var models = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in discovered.OrderBy(model => model.Id, StringComparer.Ordinal))
        {
            var limits = model.Capabilities?.Limits;
            var supports = model.Capabilities?.Supports;
            if (limits?.MaxContextWindowTokens is not > 0 || limits.MaxOutputTokens is not > 0
                || supports?.Streaming == false || supports?.ToolCalls == false
                || string.Equals(model.Policy?.State, "disabled", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(model.Id))
                continue;

            var endpoints = model.SupportedEndpoints ?? [];
            var target = registry.Resolve(model.Id);
            string api;
            string url;
            IReadOnlyList<string> efforts;
            JsonObject compat;
            var nativeGemini = GeminiModels.SupportsNativeGateway(model);
            if (nativeGemini)
            {
                api = "google-generative-ai";
                url = connection.GeminiBaseUrl + "/" + GeminiModels.NativeApiVersion;
                efforts = ["low", "medium", "high"];
                compat = new JsonObject { ["supportsStrictMode"] = false };
            }
            else if (OpenAiPassthroughModels.IsLegacyChat(model.Id)
                && (endpoints.Count == 0 || endpoints.Contains("/chat/completions", StringComparer.Ordinal)))
            {
                api = "openai-completions";
                url = connection.CodexBaseUrl;
                efforts = [];
                compat = new JsonObject
                {
                    ["supportsStore"] = false,
                    ["supportsDeveloperRole"] = false,
                    ["supportsReasoningEffort"] = false,
                    ["supportsStrictMode"] = false,
                    ["maxTokensField"] = "max_tokens",
                };
            }
            else if (model.Id == OpenAiPassthroughModels.Grok && endpoints.Contains("/responses", StringComparer.Ordinal))
            {
                api = "openai-responses";
                url = connection.CodexBaseUrl;
                // December 2026: Grok 4.7 now accepts max, including a
                // captured Pi tool request (AccountModelContractTests).
                efforts = ["minimal", "low", "medium", "high", "xhigh", "max"];
                compat = new JsonObject { ["supportsStrictMode"] = false, ["supportsLongCacheRetention"] = false };
            }
            else if (target?.Vendor == BackendVendor.CopilotResponses
                && endpoints.Contains("/responses", StringComparer.Ordinal)
                && responses.Get(target.ModelId) is { } responseProfile)
            {
                api = "openai-responses";
                url = connection.CodexBaseUrl;
                efforts = responseProfile.AcceptedEfforts;
                compat = new JsonObject { ["supportsStrictMode"] = false, ["supportsLongCacheRetention"] = false };
            }
            else if (target?.Vendor == BackendVendor.CopilotAnthropic
                && endpoints.Contains("/v1/messages", StringComparer.Ordinal)
                && (messages.Get(target.ModelId) is not null || messages.GetNearest(target.ModelId, out _, out _) is not null))
            {
                var messageProfile = messages.Get(target.ModelId);
                api = "anthropic-messages";
                url = connection.ClaudeCodeBaseUrl;
                efforts = messageProfile?.AcceptedEfforts ?? supports?.ReasoningEffort ?? [];
                compat = new JsonObject
                {
                    ["supportsLongCacheRetention"] = false,
                };
                if (messageProfile?.Thinking == ThinkingPolicy.AdaptiveOnly || supports?.AdaptiveThinking == true)
                    compat["forceAdaptiveThinking"] = true;
            }
            else
            {
                continue;
            }

            if (!seen.Add(model.Id)) continue;
            var input = new JsonArray("text");
            if (!nativeGemini && supports?.Vision == true) input.Add((JsonNode?)JsonValue.Create("image"));
            var reasoning = efforts.Any(effort => effort is not ("none" or "off"));
            var entry = new JsonObject
            {
                ["id"] = model.Id,
                ["name"] = model.Name ?? model.Id,
                ["api"] = api,
                ["baseUrl"] = url,
                ["reasoning"] = reasoning,
                ["input"] = input,
                ["contextWindow"] = limits.MaxContextWindowTokens.Value,
                ["maxTokens"] = limits.MaxOutputTokens.Value,
                ["compat"] = compat,
            };
            if (reasoning)
            {
                var map = new JsonObject();
                foreach (var level in ThinkingLevels)
                    map[level] = efforts.Contains(level, StringComparer.Ordinal) ? JsonValue.Create(level) : null;
                if (api == "openai-responses") map["off"] = efforts.Contains("none", StringComparer.Ordinal) ? "none" : null;
                entry["thinkingLevelMap"] = map;
            }
            models.Add((JsonNode)entry);
        }
        return models;
    }

    public string? Apply(ConfigPlan plan) => ConfigFileWriter.Write(plan);

    public ConfigState Read(BridgeConnection connection, ConfigScope scope)
    {
        var path = ConfigPath();
        var exists = File.Exists(path);
        var providers = exists ? ReadProviders(Parse(File.ReadAllText(path))) : null;
        var provider = providers?[ProviderId] as JsonObject;
        if (provider is null)
            return new ConfigState(ClientId, scope, path, exists, false, null, connection.CodexBaseUrl, []);
        var models = provider["models"] as JsonArray;
        var drift = new List<string>();
        if (!HasValue(provider["apiKey"], LocalKey)) drift.Add("The bridge placeholder key is missing or changed.");
        if (models is null || models.Count == 0 || models.Any(model => !HasExpectedRoute(model, connection)))
            drift.Add("Model routes are missing or point away from the current bridge port.");
        return new ConfigState(ClientId, scope, path, exists, true,
            HasValue(provider["baseUrl"], connection.CodexBaseUrl) ? connection.CodexBaseUrl : null,
            connection.CodexBaseUrl, [$"Provider: {ProviderId} ({models?.Count ?? 0} models)"], drift);
    }

    private static bool HasExpectedRoute(JsonNode? node, BridgeConnection connection)
    {
        if (node is not JsonObject model || model["api"] is not JsonValue api || !api.TryGetValue<string>(out var value))
            return false;
        var expected = value switch
        {
            "google-generative-ai" => connection.GeminiBaseUrl + "/" + GeminiModels.NativeApiVersion,
            "openai-responses" or "openai-completions" => connection.CodexBaseUrl,
            "anthropic-messages" => connection.ClaudeCodeBaseUrl,
            _ => null,
        };
        return expected is not null && HasValue(model["baseUrl"], expected);
    }

    private static bool IsLegacyProvider(JsonNode? node) =>
        node is JsonObject provider && HasValue(provider["api"], "openai-completions")
        && HasValue(provider["apiKey"], LocalKey)
        && provider["baseUrl"] is JsonValue url && url.TryGetValue<string>(out var text)
        && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && uri.AbsolutePath == "/pi/v1"
        && provider["models"] is JsonArray { Count: 1 } models
        && models[0] is JsonObject model && HasValue(model["id"], GeminiModels.Neon);

    private static bool HasValue(JsonNode? node, string expected) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text == expected;

    private static string ConfigPath()
    {
        var custom = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        var home = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");
        if (string.IsNullOrEmpty(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var directory = string.IsNullOrEmpty(custom)
            ? Path.Combine(home, ".pi", "agent")
            : custom;
        if (directory == "~")
            directory = home;
        else if (directory.StartsWith("~/", StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && directory.StartsWith("~\\", StringComparison.Ordinal)))
            directory = Path.Join(home, directory[2..]);
        directory = Path.GetFullPath(directory);
        return Path.Combine(directory, "models.json");
    }

    private static JsonObject Parse(string? original)
    {
        if (string.IsNullOrWhiteSpace(original)) return new JsonObject();
        try
        {
            return JsonNode.Parse(original) as JsonObject
                ?? throw new ClientConfigException("Pi models.json must be a JSON object.");
        }
        catch (JsonException)
        {
            throw new ClientConfigException("Pi models.json contains invalid JSON.");
        }
    }

    private static JsonObject? ReadProviders(JsonObject root) =>
        !root.ContainsKey("providers") ? null : root["providers"] as JsonObject
            ?? throw new ClientConfigException("Pi models.json providers must be a JSON object.");
}
