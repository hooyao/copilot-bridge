using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Pipeline.Routing;

namespace CopilotBridge.Cli.Hosting.ClientConfig;

internal sealed class GeminiTerminalConfigurator(string clientId) : IClientConfigurator
{
    private const string ApiKeyMode = "gemini-api-key";
    private const string PortMarker = "# copilot-bridge port ";
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ClientId => clientId;
    public IReadOnlyList<ConfigScope> SupportedScopes { get; } = [ConfigScope.Global];
    private bool IsAntigravity => ClientId == "antigravity";

    public Task<ConfigPlan> PlanAsync(BridgeConnection connection, ConfigScope scope, CancellationToken ct) =>
        Task.FromResult(Plan(connection, scope));

    public ConfigPlan Plan(BridgeConnection connection, ConfigScope scope)
    {
        var directory = DirectoryPath();
        var launcher = LauncherPath(directory);
        var existing = ReadFile(launcher);
        if (existing is not null && !TryReadLauncher(existing, out _))
            throw new ClientConfigException($"The existing launcher is not a managed {ClientId} file: {launcher}");

        var summary = new List<string> { $"Gateway: {connection.GeminiBaseUrl}" };
        ConfigPlan? companion = null;
        if (IsAntigravity)
        {
            summary.Add("The launcher selects Antigravity CLI's Gemini provider for the session.");
        }
        else
        {
            var settings = Path.Combine(directory, "settings.json");
            var original = ReadFile(settings);
            var updated = SetGeminiAuth(original);
            companion = new ConfigPlan(ClientId, scope, settings, updated, original, []);
            summary.Add($"Set security.auth.selectedType to {ApiKeyMode} in {settings}.");
        }
        summary.Add($"Launch: {DescribeLauncher(launcher)}");
        return new ConfigPlan(ClientId, scope, launcher, BuildLauncher(connection), existing, summary, companion);
    }

    public string? Apply(ConfigPlan plan)
    {
        var backup = ConfigFileWriter.Write(plan);
        if (plan.Companion is not { } companion) return backup;
        try
        {
            return ConfigFileWriter.Write(companion) ?? backup;
        }
        catch
        {
            if (plan.HasContentChanges && ReadFile(plan.TargetPath) == plan.NewContent)
            {
                if (backup is not null)
                    File.Move(backup, plan.TargetPath, overwrite: true);
                else
                    File.Delete(plan.TargetPath);
            }
            throw;
        }
    }

    public ConfigState Read(BridgeConnection connection, ConfigScope scope)
    {
        var directory = DirectoryPath();
        var launcher = LauncherPath(directory);
        var content = ReadFile(launcher);
        if (content is null)
            return new ConfigState(ClientId, scope, launcher, false, false, null, connection.GeminiBaseUrl, []);
        if (!TryReadLauncher(content, out var current))
            return new ConfigState(ClientId, scope, launcher, true, false, null, connection.GeminiBaseUrl,
                ["The launcher is not a managed copilot-bridge file."]);

        var drift = new List<string>();
        if (!IsAntigravity)
        {
            try
            {
                var settings = ParseSettings(ReadFile(Path.Combine(directory, "settings.json")));
                if (settings["security"]?["auth"]?["selectedType"]?.GetValue<string>() != ApiKeyMode)
                    drift.Add("The user settings do not select Gemini API key authentication.");
            }
            catch (Exception ex) when (ex is ClientConfigException or InvalidOperationException)
            {
                drift.Add("Gemini CLI user settings are malformed.");
            }
        }
        return new ConfigState(ClientId, scope, launcher, true, true, current!.GeminiBaseUrl, connection.GeminiBaseUrl,
            [$"Gateway: {current.GeminiBaseUrl}", $"Launch: {DescribeLauncher(launcher)}"], drift);
    }

    internal static string SetGeminiAuth(string? original)
    {
        var root = ParseSettings(original);
        var auth = GetOrAddObject(GetOrAddObject(root, "security"), "auth");
        if (auth["selectedType"] is JsonValue value && value.TryGetValue<string>(out var current)
            && current == ApiKeyMode)
            return original!;
        auth["selectedType"] = ApiKeyMode;
        return root.ToJsonString(WriteOptions) + "\n";
    }

    private static JsonObject ParseSettings(string? original)
    {
        if (string.IsNullOrWhiteSpace(original)) return new JsonObject();
        try
        {
            return JsonNode.Parse(original) as JsonObject
                ?? throw new ClientConfigException("Gemini CLI settings must be a JSON object.");
        }
        catch (JsonException)
        {
            throw new ClientConfigException("Gemini CLI settings are malformed JSON.");
        }
    }

    private static JsonObject GetOrAddObject(JsonObject owner, string key)
    {
        if (owner[key] is JsonObject nested) return nested;
        if (owner.ContainsKey(key))
            throw new ClientConfigException($"Gemini CLI settings '{key}' must be a JSON object.");
        var created = new JsonObject();
        owner[key] = created;
        return created;
    }

    private string DirectoryPath()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var custom = Environment.GetEnvironmentVariable(IsAntigravity
            ? "ANTIGRAVITY_APP_DATA_DIR" : "GEMINI_CLI_HOME");
        var root = string.IsNullOrEmpty(custom) ? profile : Path.GetFullPath(custom);
        if (IsAntigravity)
            return string.IsNullOrEmpty(custom) ? Path.Combine(root, ".gemini", "antigravity-cli") : root;
        return Path.Combine(root, ".gemini");
    }

    private static string LauncherPath(string directory) =>
        Path.Combine(directory, OperatingSystem.IsWindows() ? "copilot-bridge.ps1" : "copilot-bridge.sh");

    private static string DescribeLauncher(string path) => OperatingSystem.IsWindows()
        ? $"pwsh -File \"{path}\""
        : $"sh '{path.Replace("'", "'\"'\"'", StringComparison.Ordinal)}'";

    internal string BuildLauncher(BridgeConnection connection)
    {
        var header = PortMarker + connection.Port.ToString(CultureInfo.InvariantCulture);
        var call = IsAntigravity ? "agy --settings '{\"modelProvider\":\"gemini\"}'" : "gemini";
        var script = OperatingSystem.IsWindows() ? $$"""
            {{header}}
            $previousGeminiUrl = $env:GOOGLE_GEMINI_BASE_URL
            $previousGeminiKey = $env:GEMINI_API_KEY
            $previousGeminiVersion = $env:GOOGLE_GENAI_API_VERSION
            try {
                $env:GOOGLE_GEMINI_BASE_URL = '{{connection.GeminiBaseUrl}}'
                $env:GEMINI_API_KEY = 'copilot-bridge-local'
                $env:GOOGLE_GENAI_API_VERSION = '{{GeminiModels.NativeApiVersion}}'
                & {{call}} @args
                $clientExit = $LASTEXITCODE
            } finally {
                $env:GOOGLE_GEMINI_BASE_URL = $previousGeminiUrl
                $env:GEMINI_API_KEY = $previousGeminiKey
                $env:GOOGLE_GENAI_API_VERSION = $previousGeminiVersion
            }
            exit $clientExit
            """ : $$"""
            {{header}}
            export GOOGLE_GEMINI_BASE_URL='{{connection.GeminiBaseUrl}}'
            export GEMINI_API_KEY='copilot-bridge-local'
            export GOOGLE_GENAI_API_VERSION='{{GeminiModels.NativeApiVersion}}'
            exec {{call}} "$@"
            """;
        // Raw string literals retain the source checkout's line endings.
        return script.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    private bool TryReadLauncher(string content, out BridgeConnection? connection)
    {
        connection = null;
        var end = content.IndexOf('\n');
        if (end < PortMarker.Length || !content.StartsWith(PortMarker, StringComparison.Ordinal)
            || !int.TryParse(content.AsSpan(PortMarker.Length, end - PortMarker.Length).Trim(),
                NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
            return false;
        var current = new BridgeConnection(port);
        if (content.Replace("\r\n", "\n", StringComparison.Ordinal) != BuildLauncher(current))
            return false;
        connection = current;
        return true;
    }

    private static string? ReadFile(string path) => File.Exists(path) ? File.ReadAllText(path) : null;
}
