using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using CopilotBridge.Cli.Pipeline.Routing;
using Xunit;
using Xunit.Abstractions;

namespace CopilotBridge.Playground.Headless;

[SupportedOSPlatform("windows")]
[Trait("Category", "Integration")]
[Trait("Kind", "ClientBehavior")]
public sealed class PiNeonBehaviorTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Pi_neon_multi_tool_task_produces_client_evidence()
    {
        const string model = GeminiNeon.ModelId;
        const string provider = "copilot-bridge-neon";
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

        var config = new
        {
            providers = new Dictionary<string, object>
            {
                [provider] = new
                {
                    baseUrl = bridge.BaseUrl + "/pi/v1",
                    api = "openai-completions",
                    apiKey = "copilot-bridge-local",
                    models = new[]
                    {
                        new
                        {
                            id = model,
                            name = "Gemini 4 Neon",
                            reasoning = true,
                            input = new[] { "text" },
                            contextWindow = 1_048_576,
                            maxTokens = 65_536,
                            compat = new
                            {
                                supportsStore = false,
                                supportsDeveloperRole = false,
                                supportsReasoningEffort = true,
                                maxTokensField = "max_tokens",
                            },
                        },
                    },
                },
            },
        };
        await File.WriteAllTextAsync(Path.Combine(agent.Path, "models.json"), JsonSerializer.Serialize(config));

        var start = new ProcessStartInfo(pi)
        {
            WorkingDirectory = work.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            "--agent-dir", agent.Path, "--model", $"{provider}/{model}", "--thinking", "low",
            "--tools", "read,write,edit", "--no-session", "--offline", "--no-extensions",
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
            CaseId: "pi-neon-multiple-tools", Client: "pi", Route: "/pi/v1", Model: model,
            Scenario: ServeScenario.Passthrough, ClientExitCode: process.ExitCode,
            DurationSeconds: clock.Elapsed.TotalSeconds, TraceDir: bridge.TraceDir,
            DispatchLogPath: null, DispatchSinceUnix: 0, DispatchUntilUnix: 0,
            Prompt: prompt, ResolvedModel: model),
            await stdout, await stderr, ClientBehaviorSupport.Stamp(), out _, out _);
        output.WriteLine($"[manifest] {manifest}");
        ClientBehaviorSupport.AssertHarnessProducedEvidence(process.ExitCode, bridge.TraceDir, manifest);
    }
}
