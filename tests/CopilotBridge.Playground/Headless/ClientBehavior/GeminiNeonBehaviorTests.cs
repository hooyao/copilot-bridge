using System.Diagnostics;
using System.Runtime.Versioning;
using CopilotBridge.Cli.Hosting.ClientConfig;
using Xunit;
using Xunit.Abstractions;

namespace CopilotBridge.Playground.Headless;

[SupportedOSPlatform("windows")]
[Trait("Category", "Integration")]
[Trait("Kind", "ClientBehavior")]
public sealed class GeminiNeonBehaviorTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("gemini-cli", "gemini-4-neon")]
    [InlineData("gemini-cli", "gemini-4-carbon")]
    [InlineData("gemini-cli", "gemini-4-hydrogen")]
    [InlineData("antigravity", "gemini-4-neon")]
    [InlineData("antigravity", "gemini-4-carbon")]
    [InlineData("antigravity", "gemini-4-hydrogen")]
    public async Task Native_Gemini_client_runs_multi_tool_task(string client, string model)
    {
        const string prompt = """
            Use your native file tools to read numbers.txt in this workspace. Write their sum
            as the first line of answer.txt and their product as the second line. Then use
            a separate native file tool call to read back answer.txt and report both lines.
            Use absolute paths based on the current workspace if your tools require them.
            """;
        var gemini = client == "gemini-cli";
        using var credentials = await ImagesSdkTests.StageDirectCredentialAsync();
        using var work = ClientBehaviorSupport.NewWorkDir(client + "-neon");
        using var settings = ClientBehaviorSupport.NewWorkDir(client + "-neon-settings");
        await File.WriteAllTextAsync(Path.Combine(work.Path, "numbers.txt"), "17\n23\n41\n");
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough,
            CredentialSourceDirectory: credentials.Path,
            CredentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo,
            BridgeBinaryDirectory: Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_NATIVE_BINARY_DIRECTORY")));

        var configHomeKey = gemini ? "GEMINI_CLI_HOME" : "ANTIGRAVITY_APP_DATA_DIR";
        var configStart = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = work.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        configStart.Environment[configHomeKey] = settings.Path;
        AddArguments(configStart, typeof(GeminiTerminalConfigurator).Assembly.Location,
            "config", client, "--port", new Uri(bridge.BaseUrl).Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using (var generate = Process.Start(configStart) ?? throw new InvalidOperationException("Cannot start config."))
        {
            var configOutput = generate.StandardOutput.ReadToEndAsync();
            var configError = generate.StandardError.ReadToEndAsync();
            using var configDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await generate.WaitForExitAsync(configDeadline.Token);
            Assert.True(generate.ExitCode == 0, (await configOutput) + (await configError));
        }

        var start = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = work.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment[configHomeKey] = settings.Path;
        // The generated launcher must select the bridge's API version even
        // when the parent process has configured a different Google API.
        start.Environment["GOOGLE_GENAI_API_VERSION"] = "v1";
        var launcherDir = gemini ? Path.Combine(settings.Path, ".gemini") : settings.Path;
        AddArguments(start, "-NoProfile", "-File", Path.Combine(launcherDir, "copilot-bridge.ps1"));
        if (gemini)
        {
            var entry = Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_GEMINI_ENTRY")
                ?? throw new InvalidOperationException("Set COPILOT_BRIDGE_TEST_GEMINI_ENTRY to the reviewed gemini.js bundle.");
            var commands = Path.Combine(settings.Path, "bin");
            Directory.CreateDirectory(commands);
            await File.WriteAllTextAsync(Path.Combine(commands, "gemini.ps1"),
                $"& node '{entry.Replace("'", "''", StringComparison.Ordinal)}' @args\nexit $LASTEXITCODE\n");
            start.Environment["PATH"] = commands + Path.PathSeparator + start.Environment["PATH"];
            AddArguments(start, "--skip-trust", "--approval-mode", "auto_edit");
        }
        else
        {
            var agy = Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_AGY_EXE")
                ?? throw new InvalidOperationException("Set COPILOT_BRIDGE_TEST_AGY_EXE to the reviewed Antigravity CLI.");
            start.Environment["PATH"] = Path.GetDirectoryName(agy) + Path.PathSeparator + start.Environment["PATH"];
            AddArguments(start, "--log-file", Path.Combine(settings.Path, "agy.log"),
                "--mode", "accept-edits", "--print-timeout", "4m");
        }
        AddArguments(start, "--model", model, "--output-format", "stream-json", "-p", prompt);

        var clock = Stopwatch.StartNew();
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {client}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        var answer = Path.Combine(work.Path, "answer.txt");
        if (File.Exists(answer)) File.Copy(answer, Path.Combine(bridge.TraceDir, "gemini-answer.txt"));
        var manifest = BehaviorRun.Write(new BehaviorManifest(
            CaseId: $"{client}-{model}-multiple-tools", Client: client, Route: "/gemini", Model: model,
            Scenario: ServeScenario.Passthrough, ClientExitCode: process.ExitCode,
            DurationSeconds: clock.Elapsed.TotalSeconds, TraceDir: bridge.TraceDir,
            DispatchLogPath: null, DispatchSinceUnix: 0, DispatchUntilUnix: 0,
            Prompt: prompt, ResolvedModel: model),
            await stdout, await stderr, ClientBehaviorSupport.Stamp(), out _, out _);
        output.WriteLine($"[manifest] {manifest}");
        ClientBehaviorSupport.AssertHarnessProducedEvidence(process.ExitCode, bridge.TraceDir, manifest);
    }

    private static void AddArguments(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
    }
}
