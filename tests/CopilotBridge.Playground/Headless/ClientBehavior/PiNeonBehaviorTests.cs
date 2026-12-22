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
            yield return [GeminiModels.Neon];
            yield return [GeminiModels.Carbon];
            yield return [GeminiModels.Hydrogen];
            yield return ["gpt-6.3-astra"];
            yield return ["grok-4.7"];
            yield return ["gpt-6.2-sol"];
            yield return ["mai-code-2"];
            yield break;
        }

        var catalog = JsonNode.Parse(File.ReadAllText(catalogPath))!;
        foreach (var model in catalog["models"]!.AsArray())
        {
            var id = model!["id"]!.GetValue<string>();
            yield return [id];
        }
    }

    [Theory]
    [MemberData(nameof(ModelCases))]
    public Task Pi_configured_provider_runs_multi_tool_task(string model) =>
        RunAsync(model, "low");

    [Fact]
    public Task Pi_Grok_max_runs_multi_tool_task() => RunAsync("grok-4.7", "max");

    [Theory]
    [InlineData(GeminiModels.Neon, "xhigh")]
    [InlineData("mai-code-2.1", "off")]
    [InlineData("mai-code-2-flash", "minimal")]
    public Task Pi_native_effort_runs_multi_tool_task(string model, string effort) =>
        RunAsync(model, effort);

    [Fact]
    public Task Pi_saved_empty_key_uses_default_bridge_provider_and_executes_multiple_tools() =>
        RunAsync("gpt-6.3-astra", "medium", emptySavedKey: true);

    private async Task RunAsync(string model, string effort, bool emptySavedKey = false)
    {
        const string provider = "copilot-bridge";
        var prompt = """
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
        if (emptySavedKey)
        {
            await File.WriteAllTextAsync(Path.Combine(agent.Path, "settings.json"),
                """{"defaultProvider":"rival","defaultModel":"gpt-6.3-astra","theme":"dark"}""");
            await File.WriteAllTextAsync(Path.Combine(agent.Path, "models.json"),
                """{"providers":{"rival":{"baseUrl":"http://localhost:1/openai","api":"openai-responses","apiKey":"synthetic-rival","models":[{"id":"gpt-6.3-astra"}]}}}""");
            await File.WriteAllTextAsync(Path.Combine(agent.Path, "auth.json"),
                """{"copilot-bridge":{"type":"api_key","key":""}}""");
            await File.WriteAllTextAsync(Path.Combine(work.Path, "input.json"), """
                {"verificationCode":"PI-GENERATED-8R2W","currency":"USD","lines":[
                {"sku":"ALPHA","quantity":7,"unitCents":1299,"cancelled":false},
                {"sku":"BETA","quantity":4,"unitCents":875,"cancelled":false},
                {"sku":"GAMMA","quantity":9,"unitCents":230,"cancelled":true},
                {"sku":"DELTA","quantity":3,"unitCents":4510,"cancelled":false},
                {"sku":"EPSILON","quantity":11,"unitCents":199,"cancelled":false}],
                "rules":{"excludeCancelled":true,"discountBasisPoints":750,"shippingCents":645,
                "taxBasisPoints":825,"taxBase":"discounted merchandise plus shipping",
                "rounding":"round each discount and tax to the nearest integer cent"}}
                """);
            prompt = """
                Use actual tools sequentially, awaiting each result. Do not use bash.
                (1) Read input.json using read. (2) Compute the invoice in integer cents
                following every rule. Use write to create invoice.json with fields verificationCode,
                currency, includedSkus, excludedSkus, subtotalCents, discountCents, shippingCents,
                taxCents, totalCents, and status set to "draft". (3) Use edit to change only status
                from "draft" to "verified". (4) Use read to read invoice.json from disk. Check every
                figure against the source, then return a short final report including the verificationCode
                and total. Actually execute all four tools in that exact read/write/edit/read order.
                Do not read or write outside this directory. Do not claim completion if a tool fails.
                """;
        }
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
        string route;
        using (var discovery = new HttpClient())
        {
            var catalog = await discovery.GetStringAsync(bridge.BaseUrl + "/pi/models");
            await File.WriteAllTextAsync(Path.Combine(bridge.TraceDir, "pi-models.json"), catalog);
            if (emptySavedKey)
            {
                var settings = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(agent.Path, "settings.json")))!;
                model = settings["defaultModel"]!.GetValue<string>();
                effort = "client-default";
            }
            // The account can offer the same ID on different protocols.
            var selected = JsonNode.Parse(catalog)!["models"]!.AsArray()
                .Single(row => row!["id"]!.GetValue<string>() == model)!;
            route = new Uri(selected["baseUrl"]!.GetValue<string>()).AbsolutePath;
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
        string[] clientArguments = [
            .. emptySavedKey ? Array.Empty<string>() : ["--model", $"{provider}/{model}", "--thinking", effort],
            "--tools", "read,write,edit", "--no-session", "--offline",
            "--no-skills", "--no-mcp", "--no-context-files", "--print", "--mode", "json", prompt,
        ];
        foreach (var argument in clientArguments) start.ArgumentList.Add(argument);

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
        foreach (var name in new[] { "input.json", "invoice.json" })
            if (File.Exists(Path.Combine(work.Path, name))) File.Copy(Path.Combine(work.Path, name), Path.Combine(bridge.TraceDir, name));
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
