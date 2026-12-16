using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Pipeline.Routing;
using Xunit;
using Xunit.Abstractions;

namespace CopilotBridge.Playground.Headless;

[SupportedOSPlatform("windows")]
[Trait("Category", "Integration")]
[Trait("Kind", "ClientBehavior")]
public sealed class PiNeonBehaviorTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> ModelCases()
    {
        var catalogPath = Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_PI_MODELS_FILE");
        if (string.IsNullOrEmpty(catalogPath))
        {
            yield return [GeminiModels.Neon, "/gemini"];
            yield return ["gemini-4-carbon", "/gemini"];
            yield return ["gemini-4-hydrogen", "/gemini"];
            yield return ["gpt-6.3-astra", "/openai"];
            yield return ["grok-4.7", "/openai"];
            yield return ["gpt-6.2-sol", "/openai"];
            yield return ["mai-code-2", "/openai"];
            yield break;
        }

        var catalog = JsonNode.Parse(File.ReadAllText(catalogPath))!;
        foreach (var model in catalog["models"]!.AsArray())
        {
            var id = model!["id"]!.GetValue<string>();
            var route = new Uri(model["baseUrl"]!.GetValue<string>()).AbsolutePath;
            yield return [id, route];
        }
    }

    [Theory]
    [MemberData(nameof(ModelCases))]
    public Task Pi_configured_provider_runs_multi_tool_task(string model, string route) =>
        RunAsync(model, route, "low");

    [Fact]
    public Task Pi_Grok_max_runs_multi_tool_task() => RunAsync("grok-4.7", "/openai", "max");

    private async Task RunAsync(string model, string route, string effort)
    {
        const string provider = "copilot-bridge";
        const string prompt = """
            Use the read tool to read numbers.txt. Use write to create answer.txt with the sum
            as its first line. Then use edit to append the product as a second line. Finally,
            use read to confirm both lines. Report the actual file contents.
            Use each of the requested tools via separate tool calls.
            """;
        var pi = Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_PI_EXE")
            ?? throw new InvalidOperationException("Set COPILOT_BRIDGE_TEST_PI_EXE to the reviewed Pi binary.");
        using var credentials = await ImagesSdkTests.StageDirectCredentialAsync();
        using var work = ClientBehaviorSupport.NewWorkDir("pi-neon");
        using var agent = ClientBehaviorSupport.NewWorkDir("pi-neon-agent");
        await File.WriteAllTextAsync(Path.Combine(work.Path, "numbers.txt"), "17\n23\n41\n");
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough,
            CredentialSourceDirectory: credentials.Path,
            CredentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo,
            BridgeBinaryDirectory: Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_NATIVE_BINARY_DIRECTORY")));

        var config = new ProcessStartInfo(bridge.BridgeExecutable)
        {
            WorkingDirectory = work.Path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        var home = Environment.GetEnvironmentVariable("USERPROFILE");
        var relativeAgentPath = string.IsNullOrEmpty(home) ? agent.Path : Path.GetRelativePath(home, agent.Path);
        var agentOverride = Path.IsPathRooted(relativeAgentPath)
            ? agent.Path
            : "~/" + relativeAgentPath.Replace('\\', '/');
        config.Environment["PI_CODING_AGENT_DIR"] = agentOverride;
        foreach (var argument in new[] { "config", "pi", "--port",
            new Uri(bridge.BaseUrl).Port.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            config.ArgumentList.Add(argument);
        using (var generate = Process.Start(config) ?? throw new InvalidOperationException("Cannot start config pi."))
        {
            var configOutput = generate.StandardOutput.ReadToEndAsync();
            var configError = generate.StandardError.ReadToEndAsync();
            using var configDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            try
            {
                await generate.WaitForExitAsync(configDeadline.Token);
            }
            finally
            {
                if (!generate.HasExited) generate.Kill(entireProcessTree: true);
            }
            Assert.True(generate.ExitCode == 0, (await configOutput) + (await configError));
        }
        File.Copy(Path.Combine(agent.Path, "extensions", "copilot-bridge.ts"), Path.Combine(bridge.TraceDir, "copilot-bridge.ts"));
        using (var discovery = new HttpClient())
        {
            var catalog = await discovery.GetStringAsync(bridge.BaseUrl + "/pi/models");
            await File.WriteAllTextAsync(Path.Combine(bridge.TraceDir, "pi-models.json"), catalog);
        }
        using (var http = new HttpClient())
        using (var retired = await http.PostAsync(bridge.BaseUrl + "/pi/v1/chat/completions", null))
            Assert.Equal(System.Net.HttpStatusCode.NotFound, retired.StatusCode);

        var npm = pi.EndsWith(".js", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(npm ? "node" : pi)
        {
            WorkingDirectory = work.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["PI_CODING_AGENT_DIR"] = agentOverride;
        if (npm) start.ArgumentList.Add(pi);
        foreach (var argument in new[]
        {
            "--model", $"{provider}/{model}", "--thinking", effort,
            "--tools", "read,write,edit", "--no-session", "--offline",
            "--no-skills", "--no-mcp", "--print", "--mode", "json", prompt,
        })
            start.ArgumentList.Add(argument);

        var clock = Stopwatch.StartNew();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Pi.");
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
        if (File.Exists(answer)) File.Copy(answer, Path.Combine(bridge.TraceDir, "pi-answer.txt"));
        var manifest = BehaviorRun.Write(new BehaviorManifest(
            CaseId: $"pi-native-{model}-{effort}-multiple-tools", Client: "pi", Route: route, Model: model,
            Scenario: ServeScenario.Passthrough, ClientExitCode: process.ExitCode,
            DurationSeconds: clock.Elapsed.TotalSeconds, TraceDir: bridge.TraceDir,
            DispatchLogPath: null, DispatchSinceUnix: 0, DispatchUntilUnix: 0,
            Prompt: prompt, ResolvedModel: model),
            await stdout, await stderr, ClientBehaviorSupport.Stamp(), out _, out _);
        output.WriteLine($"[manifest] {manifest}");
        ClientBehaviorSupport.AssertHarnessProducedEvidence(process.ExitCode, bridge.TraceDir, manifest);
    }
}
