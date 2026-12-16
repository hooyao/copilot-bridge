using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Xunit.Abstractions;

namespace CopilotBridge.Playground.Headless;

/// <summary>Drives the real CLI executable against isolated global client files.</summary>
[SupportedOSPlatform("windows")]
[Trait("Category", "Integration")]
[Trait("Kind", "ApiContract")]
public sealed class ClientConfigProcessTests
{
    private readonly ITestOutputHelper _output;

    public ClientConfigProcessTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Pi_lists_the_running_bridges_models_even_with_a_stale_static_catalog()
    {
        var pi = Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_PI_EXE")
            ?? throw new InvalidOperationException("Set COPILOT_BRIDGE_TEST_PI_EXE to pi.exe or the npm CLI script.");
        using var credentials = await ImagesSdkTests.StageDirectCredentialAsync();
        using var isolated = ClientBehaviorSupport.NewWorkDir("pi-picker");
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough, CredentialSourceDirectory: credentials.Path,
            CredentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo,
            BridgeBinaryDirectory: Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_NATIVE_BINARY_DIRECTORY")));
        var environment = new Dictionary<string, string?> { ["PI_CODING_AGENT_DIR"] = isolated.Path };
        const string stale = """
            {"providers":{"copilot-bridge":{"name":"Copilot Bridge","baseUrl":"http://localhost:1/openai","apiKey":"copilot-bridge-local",
            "models":[{"id":"gpt-4.1","api":"openai-completions","baseUrl":"http://localhost:1/openai",
            "compat":{"supportsStore":false,"supportsDeveloperRole":false,"supportsReasoningEffort":false,
            "supportsStrictMode":false,"maxTokensField":"max_tokens"}}]}}}
            """;
        var file = Path.Combine(isolated.Path, "models.json");
        File.WriteAllText(file, stale);
        var port = new Uri(bridge.BaseUrl).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var config = await RunCliAsync(bridge.BridgeExecutable, ["config", "pi", "--port", port], environment);
        Assert.True(config.ExitCode == 0, config.Stderr);
        Assert.Null(JsonNode.Parse(File.ReadAllText(file))!["providers"]!["copilot-bridge"]);
        Assert.Equal(stale, File.ReadAllText(file + ".bak"));

        using var http = new HttpClient();
        var catalog = JsonNode.Parse(await http.GetStringAsync(bridge.BaseUrl + "/pi/models"))!;
        var ids = catalog["models"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()).ToArray();
        Assert.NotEmpty(ids);
        var npm = pi.EndsWith(".js", StringComparison.OrdinalIgnoreCase);
        string[] args = ["--offline", "--list-models", "copilot-bridge"];
        var list = await RunCliAsync(npm ? "node" : pi, npm ? [pi, .. args] : args, environment, isolated.Path);
        Assert.True(list.ExitCode == 0, list.Stderr);
        _output.WriteLine(list.Stdout);
        var visible = list.Stdout.Split('\n')
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(columns => columns is ["copilot-bridge", _, ..])
            .Select(columns => columns[1]);
        Assert.Equal(ids.Order(StringComparer.Ordinal), visible.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Native_image_configuration_command_preserves_the_existing_provider()
    {
        var executable = ServeProcess.LocateBridgeExecutable();
        using var isolated = ClientBehaviorSupport.NewWorkDir("native-image-config");
        var path = Path.Combine(isolated.Path, "config.toml");
        const string original = """
            model_provider = "copilot-bridge"
            [model_providers.copilot-bridge]
            base_url = "http://localhost:8765/codex"
            [model_providers.copilot-bridge.auth]
            command = "preserved-helper"
            """;
        File.WriteAllText(path, original);
        var result = await RunCliAsync(executable,
            ["config", "codex", "--native-images", "--port", "19001"],
            new Dictionary<string, string?> { ["CODEX_HOME"] = isolated.Path });
        Assert.True(result.ExitCode == 0, result.Stderr);
        var config = File.ReadAllText(path);
        Assert.Contains("model_provider = \"copilot-bridge-native-images\"", config);
        Assert.Contains("base_url = \"http://localhost:19001/openai\"", config);
        Assert.Contains("requires_openai_auth = true", config);
        Assert.Contains("enable_request_compression = false", config);
        Assert.Contains("command = \"preserved-helper\"", config);
        Assert.Equal(original, File.ReadAllText(path + ".bak"));
        var status = await RunCliAsync(executable, ["config", "status", "--port", "19001"],
            new Dictionary<string, string?>
            {
                ["CODEX_HOME"] = isolated.Path,
                ["COPILOT_BRIDGE_TEST_CLAUDE_SETTINGS_PATH"] = Path.Combine(isolated.Path, "claude.json"),
            });
        Assert.Equal(0, status.ExitCode);
        Assert.Contains("[codex / global] configured", status.Stdout);
    }

    [Theory]
    [InlineData("features = { multi_agent = true }")]
    [InlineData("features.multi_agent = true")]
    public async Task Native_image_configuration_leaves_inline_and_dotted_features_unchanged(string setting)
    {
        var executable = ServeProcess.LocateBridgeExecutable();
        using var isolated = ClientBehaviorSupport.NewWorkDir("native-image-config-conflict");
        var path = Path.Combine(isolated.Path, "config.toml");
        var original = setting + "\n";
        File.WriteAllText(path, original);
        var result = await RunCliAsync(executable,
            ["config", "codex", "--native-images"],
            new Dictionary<string, string?> { ["CODEX_HOME"] = isolated.Path });
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("features", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".bak"));
    }

    [Theory]
    [InlineData("cc")]
    [InlineData("claude-code")]
    public async Task Real_config_commands_preserve_every_client_behavior_field(string claudeCommand)
    {
        var bridge = ServeProcess.LocateBridgeExecutable();
        if (!bridge.Contains(
                $"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Isolated Claude global-path injection exists only in Debug; refusing to run a Release binary against the real user home.");

        using var isolated = ClientBehaviorSupport.NewWorkDir("real-client-config-preservation");
        var claudePath = Path.Combine(isolated.Path, "settings.json");
        var claudeOriginal = """
            {
              "env": {
                "ANTHROPIC_BASE_URL": "http://old.example/cc",
                "ANTHROPIC_AUTH_TOKEN": "user-token-secret",
                "CLAUDE_STREAM_IDLE_TIMEOUT_MS": "111111",
                "CLAUDE_BYTE_STREAM_IDLE_TIMEOUT_MS": "222222",
                "API_TIMEOUT_MS": "333333",
                "CLAUDE_CODE_MAX_RETRIES": "7",
                "CLAUDE_ENABLE_STREAM_WATCHDOG": "false",
                "CLAUDE_ENABLE_BYTE_WATCHDOG": "true",
                "_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL": "0",
                "DISABLE_ERROR_REPORTING": "false",
                "CLAUDE_CODE_DISABLE_NONSTREAMING_FALLBACK": "1"
              },
              "statusLine": { "command": "echo preserve-me" }
            }
            """;
        File.WriteAllText(claudePath, claudeOriginal);

        var claude = await RunCliAsync(
            bridge,
            ["config", claudeCommand, "--scope", "global", "--port", "19001"],
            new Dictionary<string, string?>
            {
                ["COPILOT_BRIDGE_TEST_CLAUDE_SETTINGS_PATH"] = claudePath,
            });
        _output.WriteLine(claude.Stdout);
        _output.WriteLine(claude.Stderr);
        Assert.Equal(0, claude.ExitCode);
        Assert.Contains("Configuring claude-code (global scope)", claude.Stdout);

        var env = JsonNode.Parse(File.ReadAllText(claudePath))!["env"]!;
        Assert.Equal("http://localhost:19001/claude", (string?)env["ANTHROPIC_BASE_URL"]);
        Assert.Equal("user-token-secret", (string?)env["ANTHROPIC_AUTH_TOKEN"]);
        Assert.Equal("111111", (string?)env["CLAUDE_STREAM_IDLE_TIMEOUT_MS"]);
        Assert.Equal("222222", (string?)env["CLAUDE_BYTE_STREAM_IDLE_TIMEOUT_MS"]);
        Assert.Equal("333333", (string?)env["API_TIMEOUT_MS"]);
        Assert.Equal("7", (string?)env["CLAUDE_CODE_MAX_RETRIES"]);
        Assert.Equal("false", (string?)env["CLAUDE_ENABLE_STREAM_WATCHDOG"]);
        Assert.Equal("true", (string?)env["CLAUDE_ENABLE_BYTE_WATCHDOG"]);
        Assert.Equal("0", (string?)env["_CLAUDE_CODE_ASSUME_FIRST_PARTY_BASE_URL"]);
        Assert.Equal("false", (string?)env["DISABLE_ERROR_REPORTING"]);
        Assert.Equal("1", (string?)env["CLAUDE_CODE_DISABLE_NONSTREAMING_FALLBACK"]);
        Assert.Equal(claudeOriginal, File.ReadAllText(claudePath + ".bak"));

        var codexHome = Path.Combine(isolated.Path, "codex-home");
        Directory.CreateDirectory(codexHome);
        var codexPath = Path.Combine(codexHome, "config.toml");
        var codexOriginal = """
            model = "gpt-user-choice"
            model_provider = "old"

            [model_providers.copilot-bridge]
            name = "old-name"
            base_url = "http://old.example/codex"
            wire_api = "chat"
            stream_idle_timeout_ms = 444444 # preserve idle
            request_max_retries = 1
            stream_max_retries = 2
            websocket_connect_timeout_ms = 5555
            supports_websockets = true
            query_params = { region = "user" }
            http_headers = { X-Custom = "keep" }
            env_http_headers = { Authorization = "KEEP_ENV" }

            [model_providers.rival]
            name = 'rival-preserve'
            """;
        File.WriteAllText(codexPath, codexOriginal);

        var codex = await RunCliAsync(
            bridge,
            ["config", "codex", "--port", "19001"],
            new Dictionary<string, string?> { ["CODEX_HOME"] = codexHome });
        _output.WriteLine(codex.Stdout);
        _output.WriteLine(codex.Stderr);
        Assert.Equal(0, codex.ExitCode);

        var merged = File.ReadAllText(codexPath).ReplaceLineEndings("\n");
        Assert.Contains("base_url = \"http://localhost:19001/openai\"", merged);
        Assert.Contains("model = \"gpt-user-choice\"", merged);
        Assert.Contains("stream_idle_timeout_ms = 444444 # preserve idle", merged);
        Assert.Contains("request_max_retries = 1", merged);
        Assert.Contains("stream_max_retries = 2", merged);
        Assert.Contains("websocket_connect_timeout_ms = 5555", merged);
        Assert.Contains("supports_websockets = true", merged);
        Assert.Contains("query_params = { region = \"user\" }", merged);
        Assert.Contains("http_headers = { X-Custom = \"keep\" }", merged);
        Assert.Contains("env_http_headers = { Authorization = \"KEEP_ENV\" }", merged);
        Assert.Contains("[model_providers.rival]\nname = 'rival-preserve'", merged);
        Assert.Equal(codexOriginal, File.ReadAllText(codexPath + ".bak"));
    }

    private static async Task<CliResult> RunCliAsync(
        string executable,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment,
        string? workingDirectory = null)
    {
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var pair in environment)
        {
            if (pair.Value is null) start.Environment.Remove(pair.Key);
            else start.Environment[pair.Key] = pair.Value;
        }

        using var process = new Process { StartInfo = start };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{Path.GetFileName(executable)} did not exit within 30 seconds.");
        }
        return new CliResult(process.ExitCode, await stdout, await stderr);
    }

    private sealed record CliResult(int ExitCode, string Stdout, string Stderr);
}
