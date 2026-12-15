using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Pipeline.Routing;
using Xunit;
using Xunit.Abstractions;

namespace CopilotBridge.Playground.Headless;

[SupportedOSPlatform("windows")]
[Trait("Category", "Integration")]
[Trait("Kind", "ClientBehavior")]
public sealed class NeonTranslatedClientBehaviorTests(ITestOutputHelper output)
{
    private const string Model = GeminiModels.Neon;
    private const string ReadWritePrompt = """
        Read numbers.txt using your file tools. Write the sum as the first line of
        answer.txt and the product as the second. Then use a separate tool call to
        read back the file and report both lines. Use multiple calls with real results.
        """;

    [Theory]
    [InlineData(Model, "claude-neon-multiple-tools", "/cc")]
    [InlineData(Model, "claude-canonical-neon-multiple-tools", "/claude")]
    [InlineData("gemini-4-carbon", "claude-carbon-multiple-tools", "/claude")]
    [InlineData("gemini-4-hydrogen", "claude-hydrogen-multiple-tools", "/claude")]
    [InlineData("claude-opus-5-5", "claude-native-shared-pipeline", "/claude")]
    public async Task Claude_Code_Neon_and_native_baseline_produce_client_evidence(
        string model, string caseId, string route)
    {
        var pluginSource = GeminiModels.IsKnown(model) ? null :
            Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_PLUGIN_CREDENTIAL_SOURCE_DIRECTORY");
        var directSource = GeminiModels.IsKnown(model) ? null :
            Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_DIRECT_CREDENTIAL_SOURCE_DIRECTORY");
        var mode = pluginSource is null
            ? CredentialStagingMode.PurposeBuiltDirectVersionTwo : CredentialStagingMode.CopilotPluginVersionThree;
        var source = pluginSource ?? directSource;
        using var credentials = source is null ? await ImagesSdkTests.StageDirectCredentialAsync() : null;
        using var work = ClientBehaviorSupport.NewWorkDir("claude-neon");
        using var settings = ClientBehaviorSupport.NewWorkDir("claude-neon-home");
        await File.WriteAllTextAsync(Path.Combine(work.Path, "numbers.txt"), "17\n23\n41\n");
        await using var bridge = await StartBridgeAsync(source ?? credentials!.Path, mode);
        const string prompt = ReadWritePrompt + " Use the Read and Write file tools, without any shell command.";
        var mcpConfig = Path.Combine(settings.Path, "mcp.json");
        await File.WriteAllTextAsync(mcpConfig, """{"mcpServers":{}}""");
        var result = await ClaudeProcess.RunAsync(new ClaudeInvocation(
            bridge.BaseUrl, prompt, Model: model, Effort: "low",
            AllowedTools: "Read,Write,Edit", OutputFormat: "stream-json", Verbose: true,
            AnthropicBaseUrl: bridge.BaseUrl + route,
            Bare: false, McpConfigPath: mcpConfig, WorkingDirectory: work.Path,
            ClaudeConfigDir: settings.Path, Timeout: TimeSpan.FromMinutes(6)));

        CopyResult(work.Path, bridge.TraceDir);
        WriteManifest(caseId, "claude", route, result.ExitCode,
            result.Duration, bridge.TraceDir, result.Stdout, result.Stderr, prompt, model: model);
    }

    [Fact]
    public async Task Codex_CLI_Neon_multi_tool_task_produces_client_evidence()
    {
        using var credentials = await ImagesSdkTests.StageDirectCredentialAsync();
        using var work = ClientBehaviorSupport.NewWorkDir("codex-cli-neon");
        using var settings = ClientBehaviorSupport.NewWorkDir("codex-cli-neon-home");
        await File.WriteAllTextAsync(Path.Combine(work.Path, "numbers.txt"), "17\n23\n41\n");
        await using var bridge = await StartBridgeAsync(credentials.Path);
        var result = await CodexProcess.RunAsync(new CodexInvocation(
            bridge.BaseUrl, ReadWritePrompt, Model, Timeout: TimeSpan.FromMinutes(6),
            CodexHome: settings.Path, WorkingDirectory: work.Path, ExpectedCodexVersion: CodexVersion(),
            ExtraConfig: ["model_reasoning_effort=\"low\"", "web_search=\"disabled\""]));

        CopyResult(work.Path, bridge.TraceDir);
        WriteManifest("codex-cli-neon-multiple-tools", "codex", "/codex", result.ExitCode,
            result.Duration, bridge.TraceDir, result.Stdout, result.Stderr, ReadWritePrompt);
    }

    [Theory]
    [InlineData(Model, "codex-app-server-neon-namespaced-tools")]
    [InlineData("gemini-4-carbon", "codex-carbon-namespaced-tools")]
    [InlineData("gemini-4-hydrogen", "codex-hydrogen-namespaced-tools")]
    [InlineData("gpt-6.2-sol", "codex-native-shared-pipeline")]
    public async Task Codex_app_server_Neon_and_native_baseline_produce_dispatch_evidence(string model, string caseId)
    {
        const string prompt = """
            First call the namespaced collaboration.list_agents function once to check
            the session's current agents. Do not create any agents. Then use the
            custom code-execution tool on this task. Read numbers.txt, calculate
            their sum and product, and write them on separate lines in answer.txt.
            Use a separate tool call to read back answer.txt and report both lines.
            """;
        using var credentials = await ImagesSdkTests.StageDirectCredentialAsync();
        using var work = ClientBehaviorSupport.NewWorkDir("codex-app-neon");
        using var settings = ClientBehaviorSupport.NewWorkDir("codex-app-neon-home");
        await File.WriteAllTextAsync(Path.Combine(work.Path, "numbers.txt"), "17\n23\n41\n");
        await using var bridge = await StartBridgeAsync(credentials.Path);
        var priorReasoning = GeminiModels.IsKnown(model) ? JsonNode.Parse("""
            [
              {"type":"reasoning","id":"rs_neon_summary","summary":[{"type":"summary_text","text":"Foreign model reasoning"}]},
              {"type":"reasoning","id":"rs_neon_id_only","summary":[]}
            ]
            """)!.AsArray() : null;
        var result = await CodexAppServerProcess.RunAsync(new CodexAppServerInvocation(
            bridge.BaseUrl, prompt, model, settings.Path, work.Path, CodexVersion(),
            Timeout: TimeSpan.FromMinutes(7), ModelReasoningEffort: "low",
            ModelCatalogTemplateSlug: GeminiModels.IsKnown(model) ? "gpt-6.2-sol" : null, EnableMultiAgent: true,
            InjectedItems: priorReasoning));

        CopyResult(work.Path, bridge.TraceDir);
        WriteManifest(caseId, "codex", "/openai", result.ExitCode,
            result.Duration, bridge.TraceDir, result.Stdout, result.Stderr, prompt,
            result.DispatchLogPath, result.StartedUnixSeconds, result.EndedUnixSeconds, result.ThreadId, model);
    }

    private void WriteManifest(string id, string client, string route, int exit, TimeSpan duration,
        string trace, string stdout, string stderr, string prompt, string? dispatch = null,
        long since = 0, long until = 0, string? thread = null, string model = Model)
    {
        var manifest = BehaviorRun.Write(new BehaviorManifest(
            id, client, route, model, ServeScenario.Passthrough, exit, duration.TotalSeconds, trace,
            dispatch, since, until, prompt, DispatchThreadId: thread, ResolvedModel: model),
            stdout, stderr, ClientBehaviorSupport.Stamp(), out _, out _);
        output.WriteLine($"[manifest] {manifest}");
        ClientBehaviorSupport.AssertHarnessProducedEvidence(exit, trace, manifest);
    }

    private static void CopyResult(string work, string trace)
    {
        var result = Path.Combine(work, "answer.txt");
        if (File.Exists(result)) File.Copy(result, Path.Combine(trace, "neon-answer.txt"));
    }

    private static Task<ServeHandle> StartBridgeAsync(string credential,
        CredentialStagingMode mode = CredentialStagingMode.PurposeBuiltDirectVersionTwo) =>
        ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough,
            CredentialSourceDirectory: credential,
            CredentialStagingMode: mode,
            BridgeBinaryDirectory: Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_NATIVE_BINARY_DIRECTORY")));

    private static string CodexVersion() =>
        Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_CODEX_VERSION")
        ?? throw new InvalidOperationException("Set COPILOT_BRIDGE_TEST_CODEX_VERSION to the reviewed binary version.");
}
