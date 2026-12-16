using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Auth;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Endpoints.Pi;
using CopilotBridge.Cli.Hosting.Options;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace CopilotBridge.Cli.Hosting.ClientConfig;

internal sealed class PiConfigurator(HttpClient? catalogHttp = null,
    Action<ConfigPlan, string?>? rollbackFile = null,
    Action<ConfigPlan>? beforePublish = null) : IClientConfigurator
{
    private const string Marker = "// Managed by copilot-bridge config pi";
    private static readonly JsonSerializerOptions WriteOptions = new(JsonContext.Default.Options) { WriteIndented = true };
    public string ClientId => "pi";
    public IReadOnlyList<ConfigScope> SupportedScopes { get; } = [ConfigScope.Global];

    public async Task<ConfigPlan> PlanAsync(BridgeConnection connection, ConfigScope scope, CancellationToken ct)
    {
        var path = ConfigPath();
        var original = File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
        if (original is not null && !IsManaged(original))
            throw new ClientConfigException($"An unmanaged Pi extension already exists at {path}. Move or rename that file, then rerun config pi.");

        var settingsPath = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "settings.json");
        var originalSettings = File.Exists(settingsPath) ? await File.ReadAllTextAsync(settingsPath, ct) : null;
        var settings = ParseSettings(originalSettings);
        var modelsPath = Path.Combine(Path.GetDirectoryName(settingsPath)!, "models.json");
        var originalModels = File.Exists(modelsPath) ? await File.ReadAllTextAsync(modelsPath, ct) : null;
        var migration = MigrateStaticModels(scope, modelsPath, originalModels);
        var catalog = await DiscoverAsync(connection, ct);
        var plan = BuildPlan(connection, scope, path, original, settingsPath, originalSettings, settings, catalog);
        return plan with
        {
            Companion = plan.Companion! with { Companion = migration },
            Summary = migration is null ? plan.Summary : [.. plan.Summary, .. migration.Summary],
            ReadGuards = migration is null ? [(modelsPath, originalModels)] : null,
        };
    }

    internal static ConfigPlan BuildPlan(BridgeConnection connection, ConfigScope scope, string path,
        string? original, string settingsPath, string? originalSettings, JsonObject settings, JsonArray? catalog)
    {
        var ids = catalog?.Select(row => row?["id"]?.GetValue<string>()).Where(id => !string.IsNullOrWhiteSpace(id))
            .Cast<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() ?? [];
        var previous = settings["defaultModel"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var retainUnverified = catalog is null && settings["defaultProvider"]?.ToString() == "copilot-bridge"
            && !string.IsNullOrWhiteSpace(previous);
        var selected = ids.Contains(previous, StringComparer.Ordinal) ? previous : ids.FirstOrDefault();
        settings["defaultProvider"] = "copilot-bridge";
        if (selected is not null) settings["defaultModel"] = selected;
        else if (!retainUnverified) settings.Remove("defaultModel");
        var updated = settings.ToJsonString(WriteOptions) + "\n";
        if (originalSettings is not null && JsonNode.DeepEquals(settings, ParseSettings(originalSettings))) updated = originalSettings;
        var companion = new ConfigPlan("pi", scope, settingsPath, updated, originalSettings, []);
        return new ConfigPlan("pi", scope, path, Extension(connection), original,
            [$"Live model catalog: {connection.PiModelsUrl}",
             selected is not null ? $"Default: copilot-bridge/{selected} in {settingsPath}"
                : "Extension installed; default model is unresolved. Start/sign in to the bridge, then rerun config pi.",
             "Run this bridge version, then restart Pi or run /reload and open /model.",
             "No Pi /login or API key is needed. Verify with pi --list-models copilot-bridge."], companion,
             CompletionExitCode: selected is null ? 1 : 0);
    }

    public string? Apply(ConfigPlan plan)
    {
        var applied = new List<(ConfigPlan Plan, string? Backup)>();
        string? backup = null;
        try
        {
            ValidateReadGuards(plan);
            for (ConfigPlan? current = plan; current is not null; current = current.Companion)
            {
                var existing = File.Exists(current.TargetPath) ? File.ReadAllText(current.TargetPath) : null;
                if (!string.Equals(existing, current.OriginalContent, StringComparison.Ordinal))
                    throw new ClientConfigException($"Pi configuration changed while planning: {current.TargetPath}. Rerun config pi.");
                var previous = PiConfigFileWriter.Write(current, beforePublish);
                if (current.HasContentChanges) applied.Add((current, previous));
                backup = previous ?? backup;
            }
            ValidateReadGuards(plan);
            return backup;
        }
        catch (Exception failure)
        {
            var rollbackErrors = new List<Exception>();
            foreach (var (written, previous) in applied.AsEnumerable().Reverse())
            {
                try
                {
                    if (!File.Exists(written.TargetPath) || File.ReadAllText(written.TargetPath) != written.NewContent) continue;
                    if (rollbackFile is not null) rollbackFile(written, previous);
                    else PiConfigFileWriter.Restore(written, previous);
                }
                catch (Exception restoreFailure) { rollbackErrors.Add(restoreFailure); }
            }
            if (rollbackErrors.Count > 0)
                throw new AggregateException("Pi configuration failed and some files could not be restored. Check the preserved backups.",
                    [failure, .. rollbackErrors]);
            throw;
        }
    }

    private static void ValidateReadGuards(ConfigPlan plan)
    {
        if (plan.ReadGuards is not { } guards) return;
        foreach (var (path, expected) in guards)
        {
            var actual = File.Exists(path) ? File.ReadAllText(path) : null;
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                throw new ClientConfigException($"Pi configuration changed while planning: {path}. Rerun config pi.");
        }
    }

    public ConfigState Read(BridgeConnection connection, ConfigScope scope)
    {
        var path = ConfigPath();
        var content = File.Exists(path) ? File.ReadAllText(path) : null;
        var managed = content is not null && IsManaged(content);
        var current = content?.ReplaceLineEndings("\n") == Extension(connection);
        var settingsPath = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "settings.json");
        var settings = ParseSettings(File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null);
        var drift = new List<string>();
        if (managed && !current) drift.Add("Run config pi to update the provider extension or port.");
        var modelsPath = Path.Combine(Path.GetDirectoryName(settingsPath)!, "models.json");
        if (File.Exists(modelsPath) && MigrateStaticModels(scope, modelsPath, File.ReadAllText(modelsPath)) is not null)
            drift.Add("An obsolete static bridge catalog still overrides model discovery. Rerun config pi.");
        return new ConfigState(ClientId, scope, path, content is not null, managed,
            current ? connection.PiModelsUrl : null, connection.PiModelsUrl,
            ["Provider: Copilot Bridge (dynamic catalog)",
             $"Saved default: {settings["defaultProvider"] ?? "(unset)"}/{settings["defaultModel"] ?? "(unset)"}"], drift);
    }

    internal static string Extension(BridgeConnection connection)
    {
        using var stream = typeof(PiConfigurator).Assembly.GetManifestResourceStream("CopilotBridge.PiProvider")
            ?? throw new ClientConfigException("Missing embedded Pi provider extension.");
        using var reader = new StreamReader(stream);
        return Marker + "\n" + reader.ReadToEnd().ReplaceLineEndings("\n")
            .Replace("__CATALOG_URL__", connection.PiModelsUrl, StringComparison.Ordinal)
            .Replace("__OPENAI_URL__", connection.CodexBaseUrl, StringComparison.Ordinal);
    }

    private static bool IsManaged(string text) => text.StartsWith(Marker + "\n", StringComparison.Ordinal)
        || text.StartsWith(Marker + "\r\n", StringComparison.Ordinal);

    private static JsonObject ParseSettings(string? original)
    {
        if (string.IsNullOrWhiteSpace(original)) return new JsonObject();
        try { return JsonNode.Parse(original) as JsonObject ?? throw new ClientConfigException("Pi settings.json must be a JSON object."); }
        catch (JsonException) { throw new ClientConfigException("Pi settings.json contains invalid JSON."); }
    }

    internal static ConfigPlan? MigrateStaticModels(ConfigScope scope, string path, string? original)
    {
        if (original is null) return null;
        JsonObject root;
        try { root = JsonNode.Parse(original) as JsonObject ?? throw new JsonException(); }
        catch (JsonException) { throw new ClientConfigException("Pi models.json contains invalid JSON."); }
        if (!root.ContainsKey("providers")) return null;
        if (root["providers"] is not JsonObject providers)
            throw new ClientConfigException("Pi models.json providers must be a JSON object.");
        var changed = false;
        foreach (var id in new[] { "copilot-bridge", "copilot-bridge-neon" })
        {
            if (!providers.ContainsKey(id)) continue;
            var managed = providers[id] is JsonObject entry
                && entry.All(field => field.Key is "name" or "api" or "baseUrl" or "apiKey" or "models")
                && (id != "copilot-bridge" || entry["name"]?.ToString() == "Copilot Bridge")
                && entry["apiKey"]?.ToString() == "copilot-bridge-local"
                && Uri.TryCreate(entry["baseUrl"]?.ToString(), UriKind.Absolute, out var url)
                && url.Scheme == "http" && url.IsLoopback && url.UserInfo.Length == 0
                && url.Query.Length == 0 && url.Fragment.Length == 0
                && entry["models"] is JsonArray models
                && models.All(row => IsGeneratedModel(row, url, id == "copilot-bridge-neon"))
                && (id != "copilot-bridge" || !entry.ContainsKey("api"))
                && (id != "copilot-bridge-neon" || entry["api"]?.ToString() == "openai-completions")
                && (id == "copilot-bridge" && url.AbsolutePath is "/openai" or "/codex"
                    || id == "copilot-bridge-neon" && url.AbsolutePath == "/pi/v1"
                    && models is { Count: 1 } && models[0]?["id"]?.ToString() == "gemini-4-neon");
            if (!managed)
            {
                if (id == "copilot-bridge")
                    throw new ClientConfigException("A custom copilot-bridge entry in models.json overrides the live catalog. Move or remove that entry before running config pi.");
                continue;
            }
            providers.Remove(id);
            changed = true;
        }
        return changed ? new ConfigPlan("pi", scope, path, root.ToJsonString(WriteOptions) + "\n", original,
            ["Remove obsolete managed static bridge models; preserve unrelated providers."]) : null;
    }

    private static bool IsGeneratedModel(JsonNode? row, Uri providerUrl, bool legacy)
    {
        if (row is not JsonObject model || model.Any(field => field.Key is not ("id" or "name" or "api"
            or "baseUrl" or "reasoning" or "input" or "contextWindow" or "maxTokens" or "compat" or "thinkingLevelMap")))
            return false;
        var api = model["api"]?.ToString();
        if (legacy && model["id"]?.ToString() == "gemini-4-neon")
            return (api is null or "openai-completions")
                && (!model.ContainsKey("baseUrl") || model["baseUrl"]?.ToString() == providerUrl.AbsoluteUri);
        var id = model["id"]?.ToString();
        if (id is null || !HasGeneratedProtocolAndCompatibility(id, api, model["compat"])) return false;
        var path = api switch
        {
            "openai-responses" or "openai-completions" => providerUrl.AbsolutePath,
            "anthropic-messages" => "/claude",
            "google-generative-ai" => "/gemini/v1beta",
            _ => null,
        };
        return path is not null && Uri.TryCreate(model["baseUrl"]?.ToString(), UriKind.Absolute, out var url)
            && url.GetLeftPart(UriPartial.Authority) == providerUrl.GetLeftPart(UriPartial.Authority)
            && url.AbsolutePath == path && url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0;
    }

    private static bool HasGeneratedProtocolAndCompatibility(string id, string? api, JsonNode? compatibility)
    {
        string expectedApi;
        JsonObject expected;
        if (GeminiModels.IsKnown(id))
        {
            expectedApi = "google-generative-ai";
            expected = new JsonObject { ["supportsStrictMode"] = false };
        }
        else if (OpenAiPassthroughModels.IsLegacyChat(id))
        {
            expectedApi = "openai-completions";
            expected = new JsonObject
            {
                ["supportsStore"] = false, ["supportsDeveloperRole"] = false,
                ["supportsReasoningEffort"] = false, ["supportsStrictMode"] = false, ["maxTokensField"] = "max_tokens",
            };
        }
        else if (id == OpenAiPassthroughModels.Grok || new CodexModelProfileCatalog().Get(id) is not null)
        {
            expectedApi = "openai-responses";
            expected = new JsonObject { ["supportsStrictMode"] = false, ["supportsLongCacheRetention"] = false };
        }
        else if (new ModelProfileCatalog().Get(id) is { } messages)
        {
            expectedApi = "anthropic-messages";
            expected = new JsonObject { ["supportsLongCacheRetention"] = false };
            if (messages.Thinking == ThinkingPolicy.AdaptiveOnly) expected["forceAdaptiveThinking"] = true;
            else if (compatibility is JsonObject { Count: 2 } candidate && candidate["forceAdaptiveThinking"]?.ToString() == "true")
                expected["forceAdaptiveThinking"] = true;
        }
        else return false;
        return api == expectedApi && JsonNode.DeepEquals(compatibility, expected);
    }

    private async Task<JsonArray?> DiscoverAsync(BridgeConnection connection, CancellationToken ct)
    {
        using var owned = catalogHttp is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(8) } : null;
        var http = catalogHttp ?? owned!;
        try
        {
            using var response = await http.GetAsync(connection.PiModelsUrl, ct);
            if (response.IsSuccessStatusCode)
            {
                var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
                if (root?["models"] is JsonArray models && models.All(row => row is JsonObject
                    && row["id"] is JsonValue id && id.TryGetValue<string>(out var modelId) && !string.IsNullOrWhiteSpace(modelId)
                    && row["api"] is JsonValue api && api.TryGetValue<string>(out var modelApi) && !string.IsNullOrWhiteSpace(modelApi)
                    && row["baseUrl"] is JsonValue url && url.TryGetValue<string>(out var baseUrl)
                    && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                    && uri.GetLeftPart(UriPartial.Authority) == new Uri(connection.PiModelsUrl).GetLeftPart(UriPartial.Authority)))
                    return models;
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* Try the local authenticated facade below. */ }
        ct.ThrowIfCancellationRequested();
        if (catalogHttp is not null) return null;
        // The installed bridge can be configured before its listener starts.
        // Obtain only an auth lease through the normal facade, never read credentials here.
        try
        {
            var configuration = new ConfigurationBuilder().AddBridgeAppSettings().Build();
            var factory = new SingleClientHttpClientFactory(http);
            using var auth = new AuthService(factory, onDeviceCodeIssued: null, configuration);
            if (!auth.IsAuthenticated) return null;
            var copilot = new CopilotClient(factory, auth, new CopilotHeaderFactory(),
                OptionsFactory.Create(new UpstreamRetryOptions()), OptionsFactory.Create(new UpstreamTimeoutOptions()),
                NullLogger<CopilotClient>.Instance);
            return PiModelsEndpoint.BuildModels(connection, (await copilot.GetModelsAsync(ct)).Data);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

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
        return Path.Combine(directory, "extensions", "copilot-bridge.ts");
    }
}
