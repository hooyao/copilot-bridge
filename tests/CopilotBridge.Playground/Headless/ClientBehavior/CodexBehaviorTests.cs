using System.Runtime.Versioning;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.GitHub;
using Xunit;
using Xunit.Abstractions;

namespace CopilotBridge.Playground.Headless;

/// <summary>
/// <b>Codex CLI behavior flywheel</b> — drives the real <c>codex.exe</c> through a
/// real bridge SUBPROCESS (<see cref="ServeProcess"/>, passthrough scenario, native
/// <c>/codex</c>) on tasks chosen to exercise the code paths where the shipped
/// gpt-5.6 bugs actually lived — then records a manifest pointing at codex's OWN
/// evidence so the <c>real-client-verify</c> skill can render the verdict.
/// </summary>
/// <remarks>
/// <para><b>Why this exists / what the old smokes missed.</b> The previous
/// <c>CodexLoadTaskSmokeTests</c> ran a trivial <c>echo … &gt; f; cat f</c> task
/// (default-namespace shell tools) and asserted on the bridge trace + exit code +
/// stdout canary. That is doubly blind: (1) a trivial task never reaches the
/// namespaced-collaboration / multi-agent / custom-<c>exec</c> paths where the three
/// gpt-5.6 bugs lived, and (2) codex's <c>incompatible payload</c> tool-router fatal
/// is written ONLY to <c>logs_2.sqlite</c> — the bridge stays 200 with
/// <c>function_call</c> on the wire, so every signal the smoke asserted stayed green
/// while exec was 100% broken. This suite fixes both: a load task that drives the
/// real tool loop, and a manifest that hands the verdict agent an isolated client-owned
/// <c>logs_2.sqlite</c>. Every case uses headless <c>codex app-server</c>, which starts
/// the SQLite log layer under a per-run <c>CODEX_SQLITE_HOME</c>.</para>
/// <para><b>Thin by design.</b> The xUnit assertions here only prove the harness
/// produced evidence (bridge up, client ran, trace + log captured). Whether the tool
/// actually executed — output present, no <c>ERROR codex_core::tools::router</c> /
/// <c>incompatible payload</c> — is judged by the skill from the client's own log,
/// NOT asserted here. See <see cref="ClientBehaviorSupport"/>.</para>
/// <para><b>Path coverage note.</b> <c>codex exec</c> (headless CLI) exercises the
/// function-tool loop and second-turn echoes; the namespaced-collaboration and
/// multi-agent <c>agent_message</c> shapes are emitted by the desktop Codex app's
/// multi-agent mode, which this CLI does not drive. Those shapes have direct
/// captured-byte coverage in the <c>ApiContract</c> suite
/// (<c>CodexNamespaceEchoHeadlessTests</c>, <c>CodexAgentMessageHeadlessTests</c>).
/// This behavior test drives what the CLI CAN drive — the real multi-call tool loop
/// and its dispatch outcome — which is precisely the signal the old smoke read from
/// the wrong source.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
[Trait("Category", "Integration")]
[Trait("Kind", "ClientBehavior")]
public class CodexBehaviorTests
{
    private readonly ITestOutputHelper _output;

    public CodexBehaviorTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// A genuinely multi-step tool task that forces several <c>function_call</c> /
    /// <c>function_call_output</c> round-trips (two writes then a read-back), so the
    /// real Codex tool loop and its client-owned dispatch evidence actually happen for
    /// the latest gpt id.
    /// </summary>
    [Fact]
    public async Task Codex_MultiStepToolChain_ProducesDispatchLogForVerdict()
    {
        const string canary = "codex-behavior-canary-51742";
        var prompt =
            "Do these steps in order, actually running the shell commands (do not fabricate output). "
            + "As soon as step 3 is done, give your final answer and stop:\n"
            + "1. Run `echo first-line > codex_probe.txt`.\n"
            + $"2. Run `echo {canary} >> codex_probe.txt`.\n"
            + "3. Run `cat codex_probe.txt` and tell me the exact second line, verbatim.";

        await DriveAndRecordAsync("codex-multistep-toolchain", prompt);
    }

    /// <summary>
    /// Candidate-targeted client evidence for the reviewed GPT-6 resources. Each
    /// exact id must load from <c>/codex/models</c>, route natively to Responses,
    /// preserve max effort, and complete a multi-round real tool loop.
    /// </summary>
    [Theory]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-6-sol")]
    public async Task Codex_Gpt6ReviewedModel_MultiStepToolChain_ProducesDispatchLogForVerdict(string model)
    {
        var credentialSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_PLUGIN_CREDENTIAL_SOURCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(credentialSource))
            throw new InvalidOperationException(
                "Set COPILOT_BRIDGE_TEST_PLUGIN_CREDENTIAL_SOURCE_DIRECTORY to a scratch "
                + "directory containing a freshly authorized version-3 credential.");

        var canary = model.Replace("-", "_", StringComparison.Ordinal) + "_catalog_canary_92326";
        var prompt =
            "Perform these steps with separate shell tool calls, in order. Do not fabricate output:\n"
            + $"1. Run `echo {model} > gpt6_catalog_probe.txt`.\n"
            + $"2. Run `echo {canary} >> gpt6_catalog_probe.txt`.\n"
            + "3. Run `cat gpt6_catalog_probe.txt`, report both lines verbatim, and stop.";

        await DriveAndRecordAsync(
            "codex-" + model + "-catalog-support",
            prompt,
            modelReasoningEffort: "max",
            expectedCodexVersion: "0.155.0",
            credentialSourceDirectory: credentialSource,
            credentialStagingMode: CredentialStagingMode.CopilotPluginVersionThree,
            model: model,
            resolvedModel: model);
    }

    /// <summary>
    /// Exact GPT-6.1 Sol client capture and dispatch verdict. This id is live on
    /// Copilot before the tested Codex binary has an official catalog entry, so
    /// every upstream sampling turn must retain the exact GPT-6.1 Sol id.
    /// </summary>
    [Fact]
    public async Task Codex_Gpt61Sol_MultiStepToolChain_ProducesDispatchLogForVerdict()
    {
        const string model = "gpt-6.1-sol";
        const string canary = "gpt61sol_tool_canary_10226";
        var prompt =
            "Use separate real shell tool calls in order. Do not fabricate output:\n"
            + "1. Calculate 43 * 47 with a shell command and write the result to gpt61_probe.txt.\n"
            + $"2. Append the exact line {canary} to gpt61_probe.txt with a second shell command.\n"
            + "3. Read the file with a third shell command. Report both lines verbatim, then stop.";

        await DriveAndRecordAsync(
            "codex-gpt-6-1-sol-model-support",
            prompt,
            modelReasoningEffort: "max",
            expectedCodexVersion: "0.144.6",
            model: model,
            resolvedModel: model);
    }

    [Fact]
    public async Task Codex_Gpt61Sol_PickerCatalogAndMultiToolTask_ProducesDispatchLogForVerdict()
    {
        const string model = "gpt-6.1-sol";
        const string canary = "gpt61_picker_canary_10226";
        var prompt =
            "Run three separate real shell tool calls, in order. Do not fabricate output:\n"
            + "1. Compute 43 * 47 and write the result to gpt61_picker_probe.txt.\n"
            + $"2. Append the exact line {canary} to gpt61_picker_probe.txt.\n"
            + "3. Read the file and report its two lines verbatim, then stop.";

        await DriveAndRecordAsync(
            "codex-gpt-6-1-sol-picker-support",
            prompt,
            modelReasoningEffort: "high",
            expectedCodexVersion: "0.159.0-alpha.12.1",
            model: model,
            requiredListedModel: model,
            requiredListedReasoningEfforts: ["low", "medium", "high", "xhigh", "max"],
            resolvedModel: model);
    }

    [Fact]
    public async Task Codex_Gpt61Sol_OutputHeadroomCatalog_ExecutesLiveMultiToolTask_ForVerdict()
    {
        using var credential = await StageDirectCredentialFromGitHubCliAsync();
        const string model = "gpt-6.1-sol";
        const string canary = "catalog_headroom_live_canary_1102";
        var prompt =
            "Complete this task with separate real tool operations; do not fabricate results.\n"
            + "1. Create input.json containing three records with value/weight pairs (7,2), (11,3), (13,5).\n"
            + "2. Read input.json using a shell command, compute the weighted sum, and write result.json.\n"
            + "3. Use a separate shell command to independently check that result.json contains 112; fail the command if it does not.\n"
            + $"4. Append the exact line {canary} to receipt.txt using another tool call.\n"
            + "5. Read both output files with a final tool call and report the checked value and receipt verbatim.";

        await DriveAndRecordAsync(
            "codex-gpt61-output-headroom-live",
            prompt,
            modelReasoningEffort: "high",
            expectedCodexVersion: "0.166.0-alpha.5.1",
            credentialSourceDirectory: credential.Path,
            credentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo,
            model: model,
            requiredListedModel: model,
            resolvedModel: model);
    }

    [Fact]
    public async Task Codex_CatalogOutputHeadroom_AutomaticallyCompactsAndExecutesTools_ForVerdict()
    {
        const string caseId = "codex-catalog-output-headroom";
        const string model = "gpt-6.1-sol";
        const string version = "0.166.0-alpha.5.1";
        const string canary = "catalog_headroom_compact_canary_1102";
        const string firstPrompt = "Seed the first turn, report that it is ready, and stop.";
        const string secondPrompt =
            "Continue the pending task: execute the real custom-exec file write and read operations, "
            + "then report their exact output.";

        using var work = ClientBehaviorSupport.NewWorkDir(caseId);
        using var codexHome = ClientBehaviorSupport.NewWorkDir(caseId + "-home");
        using var cache = ClientBehaviorSupport.NewWorkDir(caseId + "-catalog");
        await using var upstream = CodexContextRecoveryUpstreamServer.Start(
            work.Path, canary, catalogHeadroom: true);
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.PassthroughTestUpstream,
            TestUpstreamBaseUrl: upstream.BaseUrl,
            StreamIdleTimeoutSeconds: 30,
            KeepAliveIntervalSeconds: 0,
            CodexCatalogCacheDirectory: cache.Path,
            ForceCodexCatalogSourceAbsent: true));

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var catalog = await http.GetStringAsync(
            $"{bridge.BaseUrl}/codex/models?client_version={version}");
        var catalogEvidenceDirectory = Path.Combine(bridge.TraceDir, "catalog");
        Directory.CreateDirectory(catalogEvidenceDirectory);
        await File.WriteAllTextAsync(Path.Combine(catalogEvidenceDirectory, "models.json"), catalog);
        // Metadata evidence must not satisfy the per-request audit health gate.
        Assert.Empty(Directory.GetFiles(bridge.TraceDir, "*.json"));

        // The real client must consume the bridge resource. Deliberately omit
        // ModelContextWindow, ModelAutoCompactTokenLimit, and local catalog aliases.
        var result = await CodexAppServerProcess.RunAsync(new CodexAppServerInvocation(
            BridgeBaseUrl: bridge.BaseUrl,
            Prompt: firstPrompt,
            FollowUpPrompt: secondPrompt,
            Model: model,
            Timeout: TimeSpan.FromMinutes(3),
            CodexHome: codexHome.Path,
            WorkingDirectory: work.Path,
            ExpectedCodexVersion: version,
            ModelReasoningEffort: "high",
            RequiredListedModel: model));

        var manifestPath = BehaviorRun.Write(
            new BehaviorManifest(
                CaseId: caseId,
                Client: "codex",
                Route: "/codex",
                Model: model,
                Scenario: ServeScenario.PassthroughTestUpstream,
                ClientExitCode: result.ExitCode,
                DurationSeconds: result.Duration.TotalSeconds,
                TraceDir: bridge.TraceDir,
                DispatchLogPath: result.DispatchLogPath,
                DispatchSinceUnix: result.StartedUnixSeconds,
                DispatchUntilUnix: result.EndedUnixSeconds,
                Prompt: $"turn1={firstPrompt} turn2={secondPrompt} "
                    + $"seed_usage=800020 catalog_limit=778000 canary={canary}",
                DispatchThreadId: result.ThreadId),
            result.Stdout, result.Stderr, ClientBehaviorSupport.Stamp(), out _, out _);

        _output.WriteLine(
            $"headroom models={upstream.ModelRequests} compactions={upstream.CompactionRequests} "
            + $"context-rejections={upstream.ContextRejections} tool-output={upstream.ToolOutputRequests}");
        _output.WriteLine($"[manifest] {manifestPath}");
        _output.WriteLine(
            "[verdict] require catalog context=1050000/compact=778000, seed usage 800020, "
            + "an automatic compaction before the second ordinary turn with no context rejection, "
            + "a custom_tool_call and matching actual output, the final canary, "
            + "and zero router/dispatch fatals in the client's own SQLite log.");
        ClientBehaviorSupport.AssertHarnessProducedEvidence(
            result.ExitCode, bridge.TraceDir, manifestPath);
    }

    [Theory]
    [InlineData("gpt-5.4-nano")]
    [InlineData("gpt-6.1-terra")]
    [InlineData("mai-code-2-flash")]
    public async Task Codex_October2026Models_MultiToolTask_ProducesDispatchLogForVerdict(string model)
    {
        var source = Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_DIRECT_CREDENTIAL_SOURCE_DIRECTORY")
            ?? throw new InvalidOperationException("Set the purpose-built direct credential source directory.");
        var canary = model.Replace('-', '_') + "_model_sync_canary_102726";
        var prompt =
            "Use separate real shell tool calls in order. Do not fabricate output:\n"
            + "1. Run a shell command that computes 43 * 47 and writes the result to model_probe.txt.\n"
            + $"2. Use a second shell call to append the exact line {canary} to model_probe.txt.\n"
            + "3. Use a third shell call to read the file. Report both lines verbatim, then stop.";
        var terra = model == "gpt-6.1-terra";
        await DriveAndRecordAsync(
            "codex-october2026-" + model,
            prompt,
            modelReasoningEffort: model == "mai-code-2-flash" ? "minimal" : "low",
            expectedCodexVersion: "0.164.0-alpha.11.1",
            credentialSourceDirectory: source,
            credentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo,
            model: model,
            requiredListedModel: terra ? model : null,
            requiredListedReasoningEfforts: terra ? ["low", "medium", "high", "xhigh", "max"] : null,
            resolvedModel: model);
    }

    /// <summary>
    /// Exact-id GPT picker checks and explicit-id evidence where no official
    /// client resource exists. Verdict comes from this run's client dispatch log.
    /// </summary>
    [Theory]
    [InlineData("gpt-6.2-astra")]
    [InlineData("gpt-6.2-sol")]
    [InlineData("gpt-5.6-luna-utility")]
    [InlineData("mai-code-2")]
    public async Task Codex_November2026Models_MultiToolTask_ProducesDispatchLogForVerdict(string model)
    {
        var source = Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY")
            ?? throw new InvalidOperationException("Set the custom OAuth credential source directory.");
        var picker = model.StartsWith("gpt-6.2-", StringComparison.Ordinal);
        var canary = model.Replace('-', '_') + "_model_sync_canary_111826";
        var prompt =
            "Complete this task with separate real tool calls, inspecting each result:\n"
            + "1. Use a shell tool to create numbers.csv containing a header value and rows 43, 47, 53.\n"
            + "2. Use another shell tool to read numbers.csv, compute the sum and product, and save both to summary.txt.\n"
            + "3. Use a file editing tool to append the exact line " + canary + " to summary.txt.\n"
            + "4. Use a final shell tool to read both files and check the arithmetic. Report the sum, product and canary.";
        await DriveAndRecordAsync(
            "codex-november2026-" + model, prompt,
            modelReasoningEffort: "low",
            expectedCodexVersion: "0.167.0-alpha.4.1",
            credentialSourceDirectory: source,
            credentialStagingMode: CredentialStagingMode.CustomOAuthVersionFour,
            model: model,
            requiredListedModel: picker ? model : null,
            requiredListedReasoningEfforts: picker ? ["low", "medium", "high", "xhigh", "max"] : null,
            resolvedModel: model);
    }

    private const string Astra63ToolTask =
        "Use separate tool calls and inspect every result. "
        + "Create numbers.csv with header value and rows 43, 47, 53. "
        + "Read numbers.csv, compute the sum and product using a tool, and save both to summary.txt. "
        + "Edit summary.txt to append astra63_verified, then read both files to check your work. "
        + "Report the sum, product, and exact final line.";

    // No local window or compaction overrides. Check thread/tokenUsage/updated
    // for 997,500 effective tokens (95% of 1,050,000) alongside tool execution.
    [Fact]
    public async Task Codex_Gpt63Astra_SharedContextWindow_ExecutesLiveTools_ForVerdict()
    {
        using var credential = await StageDirectCredentialFromGitHubCliAsync();
        const string model = "gpt-6.3-astra";
        await DriveAndRecordAsync(
            "codex-gpt63-astra-shared-window", Astra63ToolTask,
            modelReasoningEffort: "low",
            expectedCodexVersion: "0.178.0-alpha.5",
            bridgeBinaryDirectory: Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_NATIVE_BINARY_DIRECTORY"),
            credentialSourceDirectory: credential.Path,
            credentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo,
            model: model,
            requiredListedModel: model,
            requiredListedReasoningEfforts: ["low", "medium", "high", "xhigh", "max", "persistent"],
            resolvedModel: model);
    }

    [Theory]
    [InlineData("low")]
    [InlineData("persistent")]
    public async Task Codex_Gpt63Astra_PickerAndCodeModeTools_ProducesDispatchLogForVerdict(string effort)
    {
        const string model = "gpt-6.3-astra";
        var source = Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY")
            ?? throw new InvalidOperationException("Set the custom OAuth credential source directory.");
        var audioPath = effort == "persistent"
            ? Environment.GetEnvironmentVariable("COPILOT_BRIDGE_TEST_ASTRA_AUDIO_FILE")
                ?? throw new InvalidOperationException("Set COPILOT_BRIDGE_TEST_ASTRA_AUDIO_FILE to the spoken WAV fixture.")
            : null;
        var task = audioPath is null
            ? Astra63ToolTask
            : Astra63ToolTask + " Transcribe the attached recording and append the last three spoken words to summary.txt before reading it back. Finish immediately after reporting the result.";
        await DriveAndRecordAsync(
            "codex-gpt63-astra-" + effort, task,
            modelReasoningEffort: effort,
            expectedCodexVersion: "0.177.4",
            credentialSourceDirectory: source,
            credentialStagingMode: CredentialStagingMode.CustomOAuthVersionFour,
            model: model,
            requiredListedModel: model,
            requiredListedReasoningEfforts: ["low", "medium", "high", "xhigh", "max", "persistent"],
            resolvedModel: model,
            localAudioPath: audioPath);
    }

    /// <summary>
    /// Candidate-targeted evidence for Copilot's internal-only Sol Fast id. This
    /// must remain separate from <see cref="ClientBehaviorSupport.LatestGpt"/>:
    /// Fast is an opt-in variant, not a replacement for the public Sol default.
    /// </summary>
    [Fact]
    public async Task Codex_SolFast_MultiToolTask_ProducesDispatchLogForVerdict()
    {
        var credentialSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_PLUGIN_CREDENTIAL_SOURCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(credentialSource))
            throw new InvalidOperationException(
                "Set COPILOT_BRIDGE_TEST_PLUGIN_CREDENTIAL_SOURCE_DIRECTORY to a scratch "
                + "directory containing a freshly authorized version-3 credential.");

        const string canary = "codex-sol-fast-canary-82856";
        var prompt =
            "Use max reasoning. First call the collaboration.list_agents function tool once and inspect its result. "
            + "Then use your code-execution tool to compute 43 * 47 (run actual code, do not compute by hand). "
            + "Run a shell command that writes the numeric result to sol_fast_probe.txt, run another shell command "
            + "that appends the exact suffix " + canary + ", then read the file, report both lines verbatim, and stop.";

        await DriveAndRecordAsync(
            "codex-sol-fast-model-support",
            prompt,
            modelReasoningEffort: "max",
            modelReasoningSummary: "detailed",
            credentialSourceDirectory: credentialSource,
            credentialStagingMode: CredentialStagingMode.CopilotPluginVersionThree,
            model: "gpt-5.6-sol-fast");
    }

    /// <summary>
    /// Exact-model client evidence for the live MAI-Code 1.1 Flash replacement.
    /// The task needs a custom patch call and a later shell readback.
    /// </summary>
    [Fact]
    public async Task Codex_Mai11Flash_MultiStepToolChain_ProducesDispatchLogForVerdict()
    {
        const string canary = "codex_mai11_flash_canary_10226";
        var prompt =
            "Use the apply_patch tool, not a shell command, to create mai11_probe.txt "
            + $"with exactly two lines: 2021 and {canary}. After the patch tool "
            + "returns, use a separate shell tool call to read the file. Report both "
            + "lines verbatim, then stop. Do not fabricate the file contents.";

        await DriveAndRecordAsync(
            "codex-mai-1-1-flash-model-support",
            prompt,
            modelReasoningEffort: "minimal",
            expectedCodexVersion: "0.144.6",
            model: "mai-code-1.1-flash",
            modelCatalogTemplateSlug: "gpt-5.5",
            resolvedModel: "mai-code-1.1-flash");
    }

    [Fact]
    public async Task Codex_BuiltInGitHubCliOAuth_DirectLeaseCompletesToolChain_ForVerdict()
    {
        var credentialSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_DIRECT_CREDENTIAL_SOURCE_DIRECTORY");
        using var stagedCredential = string.IsNullOrWhiteSpace(credentialSource)
            ? await StageDirectCredentialFromGitHubCliAsync()
            : null;
        credentialSource ??= stagedCredential!.Path;

        const string canary = "codex-direct-oauth-canary-82419";
        var prompt =
            "Do these steps in order with real shell tools; do not fabricate output:\n"
            + "1. Run a command that writes first-direct-line to direct_oauth_probe.txt.\n"
            + $"2. Run a separate command that appends {canary}.\n"
            + "3. Run a third command that reads the file, report its exact second line, and stop.";

        await DriveAndRecordAsync(
            "codex-built-in-github-cli-oauth",
            prompt,
            credentialSourceDirectory: credentialSource,
            credentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo,
            expectedBridgeLogs:
            [
                "credential migration cleanup outcome=success version=2",
                "Copilot direct lease trigger=deadline outcome=success credential_version=2",
            ]);
    }

    [Fact]
    public async Task Codex_PlaintextCredential_DirectLeaseCompletesComplexToolChain_ForVerdict()
    {
        using var stagedCredential = await StageDirectCredentialFromGitHubCliAsync();
        const string canary = "plaintext-credential-canary-62741";
        var prompt =
            "Use at least four separate calls to your code-execution tool to complete this task. "
            + "Do not batch steps into one code-execution call; run at most one shell command per call. "
            + "Do not fabricate output. "
            + "1. Write a JSON input file containing values [3,5,7,11]. "
            + "2. Write a Python or PowerShell program that reads it, computes the sum and sum of squares, "
            + "and writes a JSON report. 3. Execute the program. "
            + "4. Use another command to validate that the report has sum 26 and sum of squares 204, "
            + $"then write {canary} to a confirmation file only if both assertions pass. "
            + "5. Read the report and confirmation file using a final tool call, report their contents, and stop.";

        await DriveAndRecordAsync(
            "codex-plaintext-credential",
            prompt,
            credentialSourceDirectory: stagedCredential.Path,
            credentialStagingMode: CredentialStagingMode.PurposeBuiltPlaintextDirectVersionTwo,
            expectedBridgeLogs:
            [
                "Copilot direct lease trigger=deadline outcome=success credential_version=2",
            ],
            scenario: ServeScenario.Gpt56ToAstra,
            resolvedModel: ClientBehaviorSupport.LatestGptBackend);
    }

    [Fact]
    public async Task Codex_CopilotPluginVersionThree_ExchangeLeaseCompletesToolChain_ForVerdict()
    {
        var credentialSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_PLUGIN_CREDENTIAL_SOURCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(credentialSource))
            throw new InvalidOperationException(
                "Set COPILOT_BRIDGE_TEST_PLUGIN_CREDENTIAL_SOURCE_DIRECTORY to a scratch "
                + "directory containing a freshly authorized version-3 credential.");

        const string canary = "codex-plugin-v3-canary-82631";
        var prompt =
            "Do these steps in order with real shell tools; do not fabricate output:\n"
            + "1. Run a command that writes first-plugin-v3-line to plugin_v3_probe.txt.\n"
            + $"2. Run a separate command that appends {canary}.\n"
            + "3. Run a third command that reads the file, report its exact second line, and stop.";

        await DriveAndRecordAsync(
            "codex-copilot-plugin-version-three",
            prompt,
            credentialSourceDirectory: credentialSource,
            credentialStagingMode: CredentialStagingMode.CopilotPluginVersionThree,
            expectedBridgeLogs:
            [
                "Copilot bearer refresh trigger=deadline outcome=success",
                "credential_version=3",
            ]);
    }

    [Fact]
    public async Task Codex_CustomOAuthVersionFour_DirectLeaseCompletesToolChain_ForVerdict()
    {
        var credentialSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(credentialSource))
            throw new InvalidOperationException(
                "Set COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY to a scratch "
                + "directory containing a freshly authorized version-4 credential.");

        const string canary = "codex-custom-v4-canary-82647";
        var prompt =
            "Do these steps in order with real shell tools; do not fabricate output:\n"
            + "1. Run a command that writes first-custom-v4-line to custom_v4_probe.txt.\n"
            + $"2. Run a separate command that appends {canary}.\n"
            + "3. Run a third command that reads the file, report its exact second line, and stop.";

        await DriveAndRecordAsync(
            "codex-custom-oauth-version-four",
            prompt,
            credentialSourceDirectory: credentialSource,
            credentialStagingMode: CredentialStagingMode.CustomOAuthVersionFour,
            expectedBridgeLogs:
            [
                "Copilot direct lease trigger=deadline outcome=success credential_version=4",
            ],
            useCustomOAuthApp: true);
    }

    /// <summary>
    /// Current-client actuator for the native message-id compatibility boundary.
    /// Reasoning is disabled so any item start/completion mismatch belongs to the
    /// final visible message rather than a separate reasoning item. The semantic
    /// verdict is rendered by real-client-verify from this run's trace/stdout/log.
    /// </summary>
    [Fact]
    public async Task Codex_CurrentClient_StableMessageLifecycle_ProducesDispatchLogForVerdict()
    {
        var credentialSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(credentialSource))
            throw new InvalidOperationException(
                "Set COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY to a scratch "
                + "directory containing a freshly authorized version-4 credential.");

        const string canary = "codex-message-id-canary-61937";
        var prompt =
            "Use three separate shell command tool calls in order; do not use apply_patch and do not fabricate output:\n"
            + "1. Write first-message-id-line to message_id_probe.txt.\n"
            + $"2. Append {canary} as the second line.\n"
            + "3. Read the file. Then report only its exact second line and stop.";

        await DriveAndRecordAsync(
            "codex-message-id-stability",
            prompt,
            modelReasoningEffort: "none",
            expectedCodexVersion: "0.153.3",
            credentialSourceDirectory: credentialSource,
            credentialStagingMode: CredentialStagingMode.CustomOAuthVersionFour,
            expectedBridgeLogs:
            [
                "Copilot direct lease trigger=deadline outcome=success credential_version=4",
            ],
            useCustomOAuthApp: true);
    }

    /// <summary>
    /// Codex 0.153.3 external-tool input boundary: inject a standalone named
    /// function output with no call id, then require a real shell-tool loop. The
    /// injected event is the only place the canary appears in client input, so the
    /// verifier can prove both that the bridge preserved the authority-bearing item
    /// and that Codex continued through a later paired tool result.
    /// </summary>
    [Fact]
    public async Task Codex_StandaloneNamedFunctionOutput_ContinuesToolLoop_ForVerdict()
    {
        var credentialSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(credentialSource))
            throw new InvalidOperationException(
                "Set COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY to a scratch "
                + "directory containing a freshly authorized version-4 credential.");

        const string canary = "codex-standalone-output-canary-47261";
        var injectedItems = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "function_call_output",
                ["name"] = "notifications",
                ["namespace"] = "codex_app",
                ["output"] =
                    "An external scheduled task requires a real shell command to write "
                    + canary + " to standalone_output_probe.txt, then a separate shell "
                    + "command to read the file, and finally an exact report of the value.",
            },
        };
        const string prompt =
            "Execute the external tool event injected immediately before this turn. "
            + "Do not invent or replace its requested value. Use the required separate "
            + "shell tool calls, report the exact value read from the file, and stop.";

        await DriveAndRecordAsync(
            "codex-standalone-named-function-output",
            prompt,
            modelReasoningEffort: "low",
            expectedCodexVersion: "0.153.3",
            credentialSourceDirectory: credentialSource,
            credentialStagingMode: CredentialStagingMode.CustomOAuthVersionFour,
            expectedBridgeLogs:
            [
                "Copilot direct lease trigger=deadline outcome=success credential_version=4",
            ],
            useCustomOAuthApp: true,
            model: "gpt-5.6-sol-fast",
            injectedItems: injectedItems);
    }

    [Fact]
    public async Task Codex_CustomOAuthVersionFour_OneShotCopilot403_RotatesAndCompletesComplexToolChain_ForVerdict()
    {
        var credentialSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_CUSTOM_RECOVERY_CREDENTIAL_SOURCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(credentialSource))
            throw new InvalidOperationException(
                "Set COPILOT_BRIDGE_TEST_CUSTOM_RECOVERY_CREDENTIAL_SOURCE_DIRECTORY to a "
                + "dedicated single-use directory containing a freshly authorized version-4 "
                + $"credential and the {ServeProcess.DisposableCustomOAuthRecoveryMarkerFileName} "
                + "marker. Never reuse the B13 credential source: this run consumes its "
                + "rotating refresh token.");

        var reusableSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_CUSTOM_CREDENTIAL_SOURCE_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(reusableSource)
            && string.Equals(
                Path.GetFullPath(credentialSource),
                Path.GetFullPath(reusableSource),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "B14 custom OAuth recovery must not share B13's reusable credential source.");
        }

        const string canary = "codex-custom-v4-auth-replay-canary-82714";
        var prompt =
            "Perform these steps with real tools, in order; do not fabricate output:\n"
            + "1. Use your code-execution tool (actual code, not mental arithmetic or shell echo) "
            + "to compute the sum of integers 1 through 100.\n"
            + "2. Run a shell command that writes that numeric result as the first line of "
            + "custom_v4_auth_replay_probe.txt.\n"
            + $"3. Run a separate shell command that appends {canary} as the second line.\n"
            + "4. Run a third shell command that reads the file, report its exact two lines, and stop.";

        await DriveAndRecordAsync(
            "codex-custom-oauth-version-four-403-recovery",
            prompt,
            forceCapiForbiddenOnce: ForcedCapiForbiddenOperation.Responses,
            credentialSourceDirectory: credentialSource,
            credentialStagingMode:
                CredentialStagingMode.DisposableCustomOAuthVersionFourRecovery,
            expectedBridgeLogs:
            [
                "Copilot direct lease trigger=copilot_403 outcome=success credential_version=4",
            ],
            useCustomOAuthApp: true);
    }

    [Fact]
    public async Task Codex_MigratedVersionOne_ExchangeLeaseCompletesToolChain_ForVerdict()
    {
        var credentialSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_CREDENTIAL_SOURCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(credentialSource))
            throw new InvalidOperationException(
                "Set COPILOT_BRIDGE_TEST_CREDENTIAL_SOURCE_DIRECTORY to an installed bridge "
                + "directory containing a valid encrypted legacy github_token.dat mirror.");

        const string canary = "codex-migrated-v1-canary-39174";
        var prompt =
            "Do these steps in order with real shell tools; do not fabricate output:\n"
            + "1. Run a command that writes first-v1-line to migrated_v1_probe.txt.\n"
            + $"2. Run a separate command that appends {canary}.\n"
            + "3. Run a third command that reads the file, report its exact second line, and stop.";

        await DriveAndRecordAsync(
            "codex-migrated-version-one",
            prompt,
            credentialSourceDirectory: credentialSource,
            expectedBridgeLogs: ["credential_version=1"]);
    }

    [Fact]
    public async Task Codex_UpdaterManagedActivation_ResumesAuthAfterReadyAndCompletesToolChain_ForVerdict()
    {
        using var stagedCredential = await StageDirectCredentialFromGitHubCliAsync();
        const string canary = "codex-update-activation-canary-82531";
        var prompt =
            "Do these steps in order with real shell tools; do not fabricate output:\n"
            + "1. Run a command that writes first-update-line to update_activation_probe.txt.\n"
            + $"2. Run a separate command that appends {canary}.\n"
            + "3. Run a third command that reads the file, report its exact second line, and stop.";

        await DriveAndRecordAsync(
            "codex-updater-activation-auth-deferred",
            prompt,
            credentialSourceDirectory: stagedCredential.Path,
            credentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo,
            expectedBridgeLogsBeforeClient:
            [
                "Updater-managed target activation: deferring credential migration and network authentication until after Ready",
                "Upstream: authentication deferred until after update readiness",
                "credential migration cleanup outcome=success version=2",
                "Copilot direct lease trigger=deadline outcome=success credential_version=2",
            ],
            simulateUpdaterTargetActivation: true);
    }

    private static async Task<ClientBehaviorSupport.ScratchDir> StageDirectCredentialFromGitHubCliAsync()
    {
        var startInfo = new ProcessStartInfo("gh", "auth token --hostname github.com")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start gh for test credential staging.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var token = (await outputTask).Trim();
        var error = await errorTask;
        if (process.ExitCode != 0 || !token.StartsWith("gho_", StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Direct-auth behavior setup needs a logged-in GitHub CLI gho_ token. "
                + $"gh exited {process.ExitCode}: {error.Trim()}");

        var source = ClientBehaviorSupport.NewWorkDir("direct-auth-credential");
        var record = new CredentialFileRecord
        {
            Version = CredentialFileRecord.GitHubCliOAuthVersion,
            AccessToken = token,
            TokenType = "bearer",
            Scope = "repo,read:org,gist",
            CredentialId = Guid.NewGuid().ToString("N"),
            Generation = 1,
        };
        WriteProtectedCredential(source.Path, record);
        var residualLegacyPlaintext = Encoding.UTF8.GetBytes("ghu_disposable_residual");
        try
        {
            var entropy = Encoding.UTF8.GetBytes("copilot-bridge.github_token.v1");
            var encryptedResidual = ProtectedData.Protect(
                residualLegacyPlaintext,
                entropy,
                DataProtectionScope.CurrentUser);
            File.WriteAllBytes(Path.Combine(source.Path, "github_token.dat"), encryptedResidual);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(residualLegacyPlaintext);
        }
        return source;
    }

    [Fact]
    public void Direct_staging_rejects_a_refresh_bearing_version_one_unified_credential()
    {
        using var source = ClientBehaviorSupport.NewWorkDir("invalid-direct-credential");
        using var destination = ClientBehaviorSupport.NewWorkDir("invalid-direct-destination");
        WriteProtectedCredential(source.Path, new CredentialFileRecord
        {
            Version = CredentialFileRecord.CopilotPluginVersion,
            AccessToken = "ghu_do_not_copy",
            RefreshToken = "ghr_single_use_do_not_copy",
            CredentialId = "refresh-bearing-version-one",
            Generation = 1,
        });

        var error = Assert.Throws<InvalidOperationException>(() =>
            ServeProcess.StageExplicitCredential(
                source.Path,
                destination.Path,
                CredentialStagingMode.PurposeBuiltDirectVersionTwo));

        Assert.Contains("non-refreshable version-2", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(destination.Path, "github_credentials.dat")));
    }

    private static void WriteProtectedCredential(
        string directory,
        CredentialFileRecord record)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(
            record, JsonContext.Default.CredentialFileRecord);
        try
        {
            var entropy = Encoding.UTF8.GetBytes("copilot-bridge.github_token.v1");
            var encrypted = ProtectedData.Protect(
                plaintext,
                entropy,
                DataProtectionScope.CurrentUser);
            File.WriteAllBytes(Path.Combine(directory, "github_credentials.dat"), encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    [Fact]
    public async Task Codex_OneShotCopilot403_RefreshesAndCompletesComplexToolChain_ForVerdict()
    {
        using var stagedCredential = await StageDirectCredentialFromGitHubCliAsync();
        const string canary = "codex-auth-replay-canary-64017";
        var prompt =
            "Perform these steps with real tools, in order; do not fabricate output:\n"
            + "1. Use your code-execution tool (actual code, not mental arithmetic or shell echo) "
            + "to compute the sum of integers 1 through 100.\n"
            + "2. Run a shell command that writes that numeric result as the first line of "
            + "auth_replay_probe.txt.\n"
            + $"3. Run a separate shell command that appends {canary} as the second line.\n"
            + "4. Run a third shell command that reads the file, report its exact two lines, and stop.";

        await DriveAndRecordAsync(
            "codex-one-shot-auth-403-recovery",
            prompt,
            forceCapiForbiddenOnce: ForcedCapiForbiddenOperation.Responses,
            credentialSourceDirectory: stagedCredential.Path,
            credentialStagingMode: CredentialStagingMode.PurposeBuiltDirectVersionTwo);
    }

    /// <summary>
    /// A task shaped to drive codex's CODE-EXECUTION grammar tool (the custom
    /// <c>exec</c>) rather than a plain shell <c>function_call</c>: it asks for an
    /// in-process computation, which codex services via its code-mode <c>exec</c> tool.
    /// That is the exact path the 0.4.13 fix targets — codex 0.144.1 fatals
    /// <c>incompatible payload</c> if the bridge emits it as a <c>function_call</c>
    /// instead of a <c>custom_tool_call</c>. The plain shell task above tends toward
    /// <c>function_call</c> (which never exercises the exec fix), so this case exists to
    /// bias toward the <c>custom_tool_call</c> path. Codex still chooses its tool per
    /// run, so the verdict must confirm from the trace WHICH path ran before treating a
    /// clean log as proof of the exec fix (see references/evidence.md).
    /// </summary>
    [Fact]
    public async Task Codex_CodeComputation_DrivesCustomExecPath_ForVerdict()
    {
        const string canary = "codex-exec-canary-88431";
        var prompt =
            "Using your code-execution tool (run actual code, do not compute by hand or use a shell "
            + "echo), compute the following and then STOP:\n"
            + "1. Sum the integers from 1 to 100 inclusive.\n"
            + "2. Take that sum, convert it to a string, and append the exact suffix "
            + $"\"-{canary}\".\n"
            + "3. Report the resulting string verbatim as your final answer.";

        await DriveAndRecordAsync("codex-code-exec", prompt);
    }

    /// <summary>
    /// Route-specific Astra acceptance: the real client keeps its reviewed
    /// gpt-5.6-sol catalog identity while the copied stock appsettings resolves
    /// every inference request to gpt-6-astra. The task biases custom exec and
    /// then requires separate shell write/read calls, so the verifier can require
    /// both a client-owned dispatch verdict and a multi-turn wire round-trip.
    /// </summary>
    [Fact]
    public async Task Codex_Gpt56RoutedToAstra_ComplexToolLoop_ProducesDispatchLogForVerdict()
    {
        var credentialSource = Environment.GetEnvironmentVariable(
            "COPILOT_BRIDGE_TEST_PLUGIN_CREDENTIAL_SOURCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(credentialSource))
            throw new InvalidOperationException(
                "Set COPILOT_BRIDGE_TEST_PLUGIN_CREDENTIAL_SOURCE_DIRECTORY to a scratch "
                + "directory containing a freshly authorized version-3 credential.");

        const string canary = "codex-astra-route-canary-69073";
        var prompt =
            "Use your code-execution tool to calculate the sum of the integers from 1 through 120; "
            + "run actual code and do not calculate it by hand. Then use separate shell command tool calls "
            + "to write the numeric result as the first line of astra_route_probe.txt, append the exact suffix "
            + canary + " as the second line, and read the file. Report both exact lines and stop.";

        await DriveAndRecordAsync(
            "codex-gpt56-to-astra-route",
            prompt,
            modelReasoningEffort: "none",
            credentialSourceDirectory: credentialSource,
            credentialStagingMode: CredentialStagingMode.CopilotPluginVersionThree,
            scenario: ServeScenario.Gpt56ToAstra,
            resolvedModel: ClientBehaviorSupport.LatestGptBackend);
    }

    [Fact]
    public async Task Codex_XhighReasoningAndCustomExec_PreservesNativeResponse_ForVerdict()
    {
        const string canary = "codex-reasoning-fidelity-canary-73159";
        var prompt =
            "Use xhigh reasoning. First call the collaboration.list_agents function tool once and inspect its result. "
            + "After that, use your code-execution tool (run actual code, do not compute by hand). "
            + "Compute 37 * 41, append the exact suffix "
            + $"\"-{canary}\", report the resulting string verbatim, and then STOP.";

        await DriveAndRecordAsync(
            "codex-xhigh-reasoning-fidelity",
            prompt,
            modelReasoningEffort: "xhigh",
            modelReasoningSummary: "detailed");
    }

    [Fact]
    public async Task Codex_CommandAuthCatalog_CarriesContextBeyond272k_AndExecutesMultiToolTask()
    {
        await DriveLongContextCatalogCaseAsync(
            caseId: "codex-command-auth-long-context",
            canary: "codex-long-context-canary-1050000",
            forceModelsFailure: false);
    }

    [Fact]
    public async Task Codex_CommandAuthCatalog_RecoversFromModelsFailure_AfterSafeBaselineRun()
    {
        await DriveLongContextCatalogCaseAsync(
            caseId: "codex-command-auth-models-failure-fallback",
            canary: "codex-models-fallback-canary-372000",
            forceModelsFailure: true);

        await DriveLongContextCatalogCaseAsync(
            caseId: "codex-command-auth-models-recovery",
            canary: "codex-models-recovery-canary-1050000",
            forceModelsFailure: false);
    }

    /// <summary>
    /// The client's exact tag does not exist upstream — the real skew, since OpenAI
    /// ships Codex builds before tagging the release. A confirmed 404 must serve the
    /// bridge's compile-time bundled snapshot (still Copilot-uplifted) instead of the
    /// metadata error that previously repeated every few minutes, and the client must
    /// go on to execute a real multi-step tool task on it.
    /// </summary>
    [Fact]
    public async Task Codex_AbsentUpstreamTag_ServesBundledCatalog_AndExecutesMultiToolTask()
    {
        const string canary = "codex-bundled-fallback-canary-1050000";
        using var cache = ClientBehaviorSupport.NewWorkDir("codex-bundled-fallback-cache");
        var prompt =
            "Perform these steps with separate shell tool calls, in order. Do not fabricate output:\n" +
            "1. Run `echo first-bundled-line > codex_bundled_probe.txt`.\n" +
            $"2. Run `echo {canary} >> codex_bundled_probe.txt`.\n" +
            "3. Run `cat codex_bundled_probe.txt`, report its exact second line, and stop.";

        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough,
            // A private empty cache dir is essential: a validated entry from any
            // earlier run legitimately outranks the bundled snapshot, so sharing
            // the default cache would satisfy the request from disk and never
            // reach the confirmed-absence branch this case exists to exercise.
            CodexCatalogCacheDirectory: cache.Path,
            ForceCodexCatalogSourceAbsent: true));
        using var work = ClientBehaviorSupport.NewWorkDir("codex-bundled-fallback");
        using var codexHome = ClientBehaviorSupport.NewWorkDir("codex-bundled-fallback-home");
        var result = await CodexAppServerProcess.RunAsync(new CodexAppServerInvocation(
            BridgeBaseUrl: bridge.BaseUrl,
            Prompt: prompt,
            Model: ClientBehaviorSupport.LatestGpt,
            Timeout: TimeSpan.FromMinutes(8),
            CodexHome: codexHome.Path,
            WorkingDirectory: work.Path,
            ExpectedCodexVersion: ClientBehaviorSupport.CodexVersion));

        var manifestPath = BehaviorRun.Write(
            new BehaviorManifest(
                CaseId: "codex-bundled-catalog-fallback",
                Client: "codex",
                Route: "/codex",
                Model: ClientBehaviorSupport.LatestGpt,
                Scenario: ServeScenario.Passthrough,
                ClientExitCode: result.ExitCode,
                DurationSeconds: result.Duration.TotalSeconds,
                TraceDir: bridge.TraceDir,
                DispatchLogPath: result.DispatchLogPath,
                DispatchSinceUnix: result.StartedUnixSeconds,
                DispatchUntilUnix: result.EndedUnixSeconds,
                Prompt: $"forced_source_absent=true, canary={canary}",
                DispatchThreadId: result.ThreadId),
            result.Stdout,
            result.Stderr,
            ClientBehaviorSupport.Stamp(),
            out _,
            out _);

        _output.WriteLine($"[manifest] {manifestPath}");
        _output.WriteLine($"dispatch thread={result.ThreadId}, turn status={result.TurnStatus}");
        ClientBehaviorSupport.AssertHarnessProducedEvidence(result.ExitCode, bridge.TraceDir, manifestPath);
    }

    [Fact]
    public async Task Codex_ExactCatalog_OnlineThenOfflineRestart_UsesPersistentStaleCache()    {
        using var cache = ClientBehaviorSupport.NewWorkDir("codex-source-cache-persistent");
        using var onlineHome = ClientBehaviorSupport.NewWorkDir("codex-source-cache-online-home");
        using var offlineHome = ClientBehaviorSupport.NewWorkDir("codex-source-cache-offline-home");

        await DrivePersistentCatalogRunAsync(
            "codex-exact-catalog-online",
            "codex-exact-online-canary-1050000",
            cache.Path,
            onlineHome.Path,
            forceSourceFailure: false);

        var record = Assert.Single(Directory.EnumerateFiles(cache.Path, "catalog-*.cache"));
        AgeDiskRecordBeyondSourceTtl(record);

        await DrivePersistentCatalogRunAsync(
            "codex-exact-catalog-offline-restart",
            "codex-exact-offline-canary-1050000",
            cache.Path,
            offlineHome.Path,
            forceSourceFailure: true);
    }

    /// <summary>
    /// Real-client accounting leg. Turn one creates a large encrypted reasoning
    /// item at low authoritative usage. Turn two remains below the isolated limit
    /// at pre-turn, then receives a tool-bearing response whose reported usage is
    /// still below the limit while Codex's fallback estimate would push it over.
    /// The bridge-owned header must keep Codex on the normal tool follow-up instead
    /// of issuing a mid-turn compaction request.
    /// </summary>
    [Fact]
    public async Task Codex_ReasoningIncluded_PreventsFalsePostSamplingCompact_ForVerdict()
    {
        const string caseId = "codex-reasoning-included-accounting";
        const string canary = "codex-reasoning-accounting-canary-91827";
        const string firstPrompt =
            "Prepare the requested private reasoning state, reply that the first turn is ready, and stop.";
        const string secondPrompt =
            "Now execute the requested real tool task: write the supplied canary to a file, "
            + "read it back with a separate nested operation, report the exact canary, and stop.";

        using var work = ClientBehaviorSupport.NewWorkDir(caseId);
        using var codexHome = ClientBehaviorSupport.NewWorkDir(caseId + "-home");
        await using var upstream = ReasoningAccountingUpstreamServer.Start(work.Path, canary);
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.PassthroughTestUpstream,
            TestUpstreamBaseUrl: upstream.BaseUrl,
            StreamIdleTimeoutSeconds: 30,
            KeepAliveIntervalSeconds: 0));

        var result = await CodexAppServerProcess.RunAsync(new CodexAppServerInvocation(
            BridgeBaseUrl: bridge.BaseUrl,
            Prompt: firstPrompt,
            FollowUpPrompt: secondPrompt,
            Model: ClientBehaviorSupport.LatestGpt,
            Timeout: TimeSpan.FromMinutes(3),
            CodexHome: codexHome.Path,
            WorkingDirectory: work.Path,
            ExpectedCodexVersion: ClientBehaviorSupport.CodexVersion,
            ModelReasoningEffort: "max",
            ModelReasoningSummary: "detailed",
            ModelContextWindow: 1_000,
            ModelAutoCompactTokenLimit: 900));

        // Harness/Gate-1 assertions only: the real client reached both user turns
        // and echoed the actual custom-tool output. The verifier—not xUnit—judges
        // whether a compaction appeared, the header boundary was truthful, and the
        // client's router log stayed clean.
        Assert.True(upstream.TurnRequests >= 2,
            $"Codex did not reach both turn samplings (turns={upstream.TurnRequests}).");
        Assert.True(upstream.CompleteReasoningReplayRequests >= 1,
            "Codex never replayed the complete first-turn reasoning item on turn two.");
        Assert.True(upstream.ToolOutputRequests >= 1,
            "Codex never echoed the custom exec output to the deterministic upstream.");

        var manifestPath = BehaviorRun.Write(
            new BehaviorManifest(
                CaseId: caseId,
                Client: "codex",
                Route: "/codex",
                Model: ClientBehaviorSupport.LatestGpt,
                Scenario: ServeScenario.PassthroughTestUpstream,
                ClientExitCode: result.ExitCode,
                DurationSeconds: result.Duration.TotalSeconds,
                TraceDir: bridge.TraceDir,
                DispatchLogPath: result.DispatchLogPath,
                DispatchSinceUnix: result.StartedUnixSeconds,
                DispatchUntilUnix: result.EndedUnixSeconds,
                Prompt: $"turn1={firstPrompt} turn2={secondPrompt} "
                    + $"limit=900 context=1000 canary={canary}",
                DispatchThreadId: result.ThreadId),
            result.Stdout,
            result.Stderr,
            ClientBehaviorSupport.Stamp(),
            out _,
            out _);

        _output.WriteLine(
            $"reasoning accounting upstream={upstream.BaseUrl} "
            + $"turns={upstream.TurnRequests} reasoning-replay={upstream.CompleteReasoningReplayRequests} "
            + $"tool-output={upstream.ToolOutputRequests} "
            + $"compactions={upstream.CompactionRequests}");
        _output.WriteLine($"bridge={bridge.BaseUrl} trace={bridge.TraceDir}");
        _output.WriteLine(
            $"dispatch log={result.DispatchLogPath} thread={result.ThreadId} "
            + $"window=[{result.StartedUnixSeconds},{result.EndedUnixSeconds}]");
        _output.WriteLine($"[manifest] {manifestPath}");
        _output.WriteLine(
            "[verdict] require zero request_kind=compaction, raw upstream-resp header absent, "
            + "inbound-resp X-Reasoning-Included=true before every successful stream, a native "
            + "custom_tool_call plus matching output, the exact canary, no abort, and zero "
            + "router/dispatch fatals in Codex's own SQLite log.");

        ClientBehaviorSupport.AssertHarnessProducedEvidence(
            result.ExitCode, bridge.TraceDir, manifestPath);
    }

    [Fact]
    public async Task Codex_ContextWindow400_TrimsCompactionAndCompletesToolTurn_ForVerdict()
    {
        const string caseId = "codex-native-context-recovery";
        const string canary = "codex-context-recovery-canary-64082";
        const string firstPrompt =
            "Seed the bounded first turn, report that it is ready, and stop.";
        const string secondPrompt =
            "After any required context recovery, execute the requested real tool task, "
            + "report the exact canary, and stop.";

        using var work = ClientBehaviorSupport.NewWorkDir(caseId);
        using var codexHome = ClientBehaviorSupport.NewWorkDir(caseId + "-home");
        await using var upstream = CodexContextRecoveryUpstreamServer.Start(work.Path, canary);
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.PassthroughTestUpstream,
            TestUpstreamBaseUrl: upstream.BaseUrl,
            StreamIdleTimeoutSeconds: 30,
            KeepAliveIntervalSeconds: 0));

        var result = await CodexAppServerProcess.RunAsync(new CodexAppServerInvocation(
            BridgeBaseUrl: bridge.BaseUrl,
            Prompt: firstPrompt,
            FollowUpPrompt: secondPrompt,
            Model: ClientBehaviorSupport.LatestGpt,
            Timeout: TimeSpan.FromMinutes(3),
            CodexHome: codexHome.Path,
            WorkingDirectory: work.Path,
            ExpectedCodexVersion: ClientBehaviorSupport.CodexVersion,
            ModelReasoningEffort: "max",
            ModelReasoningSummary: "detailed",
            ModelContextWindow: 1_000,
            ModelAutoCompactTokenLimit: 850));

        Assert.Equal(1, upstream.ContextRejections);
        Assert.True(upstream.CompactionRequests >= 2,
            $"Codex did not retry compaction (requests={upstream.CompactionRequests}).");
        Assert.True(upstream.ReducedCompactionRequests >= 1,
            "Codex never retried compaction with reduced retained history.");
        Assert.True(upstream.ToolOutputRequests >= 1,
            "Codex never echoed the post-compact custom exec output.");

        var manifestPath = BehaviorRun.Write(
            new BehaviorManifest(
                CaseId: caseId,
                Client: "codex",
                Route: "/codex",
                Model: ClientBehaviorSupport.LatestGpt,
                Scenario: ServeScenario.PassthroughTestUpstream,
                ClientExitCode: result.ExitCode,
                DurationSeconds: result.Duration.TotalSeconds,
                TraceDir: bridge.TraceDir,
                DispatchLogPath: result.DispatchLogPath,
                DispatchSinceUnix: result.StartedUnixSeconds,
                DispatchUntilUnix: result.EndedUnixSeconds,
                Prompt: $"turn1={firstPrompt} turn2={secondPrompt} "
                    + $"limit=850 context=1000 canary={canary}",
                DispatchThreadId: result.ThreadId),
            result.Stdout,
            result.Stderr,
            ClientBehaviorSupport.Stamp(),
            out _,
            out _);

        _output.WriteLine(
            $"context recovery upstream={upstream.BaseUrl} turns={upstream.TurnRequests} "
            + $"compactions={upstream.CompactionRequests} rejected={upstream.ContextRejections} "
            + $"reduced={upstream.ReducedCompactionRequests} tool-output={upstream.ToolOutputRequests}");
        _output.WriteLine($"bridge={bridge.BaseUrl} trace={bridge.TraceDir}");
        _output.WriteLine(
            $"dispatch log={result.DispatchLogPath} thread={result.ThreadId} "
            + $"window=[{result.StartedUnixSeconds},{result.EndedUnixSeconds}]");
        _output.WriteLine($"[manifest] {manifestPath}");
        _output.WriteLine(
            "[verdict] require raw upstream 400 plus client-facing response.failed/"
            + "context_length_exceeded, a smaller compaction retry, successful compact summary, "
            + "custom_tool_call plus matching output, final canary, no generic bad-request/abort, "
            + "and zero router/dispatch fatals in Codex's own SQLite log.");

        ClientBehaviorSupport.AssertHarnessProducedEvidence(
            result.ExitCode, bridge.TraceDir, manifestPath);
    }

    /// <summary>
    /// Native Codex keepalive behavior: the deterministic Responses upstream emits
    /// <c>response.created</c>, stays byte-silent for longer than this run's isolated
    /// Codex parsed-event watchdog, then resumes with a custom <c>exec</c> call. The
    /// exec performs two nested shell operations and the upstream returns final text
    /// only after Codex echoes the actual tool output on the next request.
    /// </summary>
    [Fact]
    public async Task Codex_SilentResponsesTurn_SurvivesViaSharedKeepaliveDeadline_ForVerdict()
    {
        const string caseId = "codex-native-keepalive-survives-silence";
        const string canary = "codex-keepalive-canary-86317";
        using var work = ClientBehaviorSupport.NewWorkDir(caseId);
        using var codexHome = ClientBehaviorSupport.NewWorkDir(caseId + "-home");

        // 7s exceeds Codex's isolated 3s parsed-event watchdog. The bridge pings at
        // 1s and retains authority with a 20s upstream-idle deadline.
        var silence = TimeSpan.FromSeconds(7);
        await using var upstream = SilentResponsesUpstreamServer.Start(work.Path, canary, silence);
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.PassthroughTestUpstream,
            TestUpstreamBaseUrl: upstream.BaseUrl,
            StreamIdleTimeoutSeconds: 20,
            KeepAliveIntervalSeconds: 1));

        var prompt =
            "Execute the requested multi-step tool task: write the supplied canary to a file, "
            + "read the file back with a separate tool operation, then report the exact canary and stop.";
        var result = await CodexAppServerProcess.RunAsync(new CodexAppServerInvocation(
            BridgeBaseUrl: bridge.BaseUrl,
            Prompt: prompt,
            Model: ClientBehaviorSupport.LatestGpt,
            Timeout: TimeSpan.FromMinutes(3),
            CodexHome: codexHome.Path,
            WorkingDirectory: work.Path,
            ExpectedCodexVersion: ClientBehaviorSupport.CodexVersion,
            StreamIdleTimeoutMs: 3_000));

        var manifestPath = BehaviorRun.Write(
            new BehaviorManifest(
                CaseId: caseId,
                Client: "codex",
                Route: "/codex",
                Model: ClientBehaviorSupport.LatestGpt,
                Scenario: ServeScenario.PassthroughTestUpstream,
                ClientExitCode: result.ExitCode,
                DurationSeconds: result.Duration.TotalSeconds,
                TraceDir: bridge.TraceDir,
                DispatchLogPath: result.DispatchLogPath,
                DispatchSinceUnix: result.StartedUnixSeconds,
                DispatchUntilUnix: result.EndedUnixSeconds,
                Prompt: prompt,
                DispatchThreadId: result.ThreadId),
            result.Stdout, result.Stderr, ClientBehaviorSupport.Stamp(),
            out _, out _);

        _output.WriteLine(
            $"silent responses upstream={upstream.BaseUrl} silence={silence} "
            + $"sampling={upstream.SamplingRequests} tool-output={upstream.ToolOutputRequests}");
        _output.WriteLine($"bridge={bridge.BaseUrl} trace={bridge.TraceDir}");
        _output.WriteLine(
            $"dispatch log={result.DispatchLogPath} thread={result.ThreadId} "
            + $"window=[{result.StartedUnixSeconds},{result.EndedUnixSeconds}]");
        _output.WriteLine($"[manifest] {manifestPath}");
        _output.WriteLine(
            "[verdict] require injected:true ping events across the 7s silence, a native "
            + "custom_tool_call plus matching output on the next request, the exact canary, "
            + "and zero idle-timeout/router-fatal rows in Codex's own SQLite log.");

        ClientBehaviorSupport.AssertHarnessProducedEvidence(
            result.ExitCode, bridge.TraceDir, manifestPath);
    }

    /// <summary>
    /// Real Codex retry scope: the first sampling stream completes reasoning[0] and
    /// message[1], then goes silent so the bridge emits a retryable
    /// <c>response.failed</c> whose compacted output keeps message identity. With isolated
    /// provider values (request retries 1, stream retries 2), Codex must begin a new
    /// sampling attempt, execute the returned custom exec tool, echo its output, and
    /// finish. Client-owned SQLite is the semantic verdict.
    /// </summary>
    [Fact]
    public async Task Codex_RetryableBridgeStreamTimeout_UsesConfiguredStreamRetries_ForVerdict()
    {
        const string caseId = "codex-native-retryable-stream-timeout";
        const string canary = "codex-stream-retry-canary-47291";
        using var work = ClientBehaviorSupport.NewWorkDir(caseId);
        using var codexHome = ClientBehaviorSupport.NewWorkDir(caseId + "-home");
        var observedCodexConfig = Path.Combine(codexHome.Path, "config.toml");
        File.WriteAllText(observedCodexConfig, """
            model_provider = "copilot-bridge"
            [model_providers.copilot-bridge]
            name = "copilot-bridge"
            base_url = "http://localhost:8765/codex"
            wire_api = "responses"
            stream_idle_timeout_ms = 5000
            request_max_retries = 1
            stream_max_retries = 2
            """);
        await using var upstream = SilentResponsesUpstreamServer.Start(
            work.Path,
            canary,
            silence: TimeSpan.Zero,
            failFirstSampling: true,
            failFirstHttpRequest: true,
            firstFailureSilence: TimeSpan.FromSeconds(10));
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.PassthroughTestUpstream,
            TestUpstreamBaseUrl: upstream.BaseUrl,
            StreamIdleTimeoutSeconds: 1,
            KeepAliveIntervalSeconds: 0,
            ClaudeSettingsPath: Path.Combine(work.Path, "missing-claude-settings.json"),
            CodexConfigPath: observedCodexConfig,
            ClaudeVersion: "2.1.221"));

        var prompt =
            "Execute the requested multi-step tool task: write the supplied canary to a file, "
            + "read it back with a separate nested operation, report the exact canary, and stop.";
        var result = await CodexAppServerProcess.RunAsync(new CodexAppServerInvocation(
            BridgeBaseUrl: bridge.BaseUrl,
            Prompt: prompt,
            Model: ClientBehaviorSupport.LatestGpt,
            Timeout: TimeSpan.FromMinutes(3),
            CodexHome: codexHome.Path,
            WorkingDirectory: work.Path,
            ExpectedCodexVersion: ClientBehaviorSupport.CodexVersion,
            StreamIdleTimeoutMs: 5_000,
            RequestMaxRetries: 1,
            StreamMaxRetries: 2));

        // Gate 1: this run must actually have crossed the retry boundary before its
        // later custom-tool loop; otherwise clean client logs would be inconclusive.
        Assert.Equal(1, upstream.HttpFailedRequests);
        Assert.Equal(1, upstream.TimedOutSamplingRequests);
        Assert.True(upstream.SamplingRequests >= 3,
            $"Codex did not cross both retry boundaries (sampling={upstream.SamplingRequests}).");
        Assert.True(upstream.ToolOutputRequests >= 1,
            "Codex never echoed the custom exec output to the deterministic upstream.");

        var manifestPath = BehaviorRun.Write(
            new BehaviorManifest(
                CaseId: caseId,
                Client: "codex",
                Route: "/codex",
                Model: ClientBehaviorSupport.LatestGpt,
                Scenario: ServeScenario.PassthroughTestUpstream,
                ClientExitCode: result.ExitCode,
                DurationSeconds: result.Duration.TotalSeconds,
                TraceDir: bridge.TraceDir,
                DispatchLogPath: result.DispatchLogPath,
                DispatchSinceUnix: result.StartedUnixSeconds,
                DispatchUntilUnix: result.EndedUnixSeconds,
                Prompt: prompt,
                DispatchThreadId: result.ThreadId),
            result.Stdout,
            result.Stderr,
            ClientBehaviorSupport.Stamp(),
            out _,
            out _);

        _output.WriteLine(
            $"retry upstream={upstream.BaseUrl} http-failed={upstream.HttpFailedRequests} "
            + $"timed-out={upstream.TimedOutSamplingRequests} "
            + $"sampling={upstream.SamplingRequests} tool-output={upstream.ToolOutputRequests}");
        _output.WriteLine($"bridge={bridge.BaseUrl} trace={bridge.TraceDir}");
        _output.WriteLine(bridge.StderrAll);
        _output.WriteLine(
            $"dispatch log={result.DispatchLogPath} thread={result.ThreadId} "
            + $"window=[{result.StartedUnixSeconds},{result.EndedUnixSeconds}]");
        _output.WriteLine($"[manifest] {manifestPath}");
        _output.WriteLine(
            "[verdict] require one reasoning[0]+message[1] bridge stream_idle failure whose "
            + "response.failed.output[0] keeps the message-added id, followed by a new sampling "
            + "request, custom_tool_call + matching output, final canary, no abort, and zero router fatals "
            + "in Codex's own SQLite window (request retries=1, stream retries=2).");

        ClientBehaviorSupport.AssertHarnessProducedEvidence(
            result.ExitCode, bridge.TraceDir, manifestPath);
    }

    /// <summary>
    /// Shared driver: boot a real bridge subprocess (passthrough), run real Codex
    /// app-server on the prompt at the latest gpt id, and write its isolated SQLite
    /// dispatch evidence to the run manifest. The xUnit layer asserts ONLY the harness
    /// contract; the verdict skill reads the per-run database and exact thread id.
    /// </summary>
    private async Task DriveAndRecordAsync(
        string caseId,
        string prompt,
        string? modelReasoningEffort = null,
        string? modelReasoningSummary = null,
        string expectedCodexVersion = ClientBehaviorSupport.CodexVersion,
        ForcedCapiForbiddenOperation? forceCapiForbiddenOnce = null,
        string? credentialSourceDirectory = null,
        CredentialStagingMode credentialStagingMode = CredentialStagingMode.LegacyRawMirror,
        IReadOnlyList<string>? expectedBridgeLogs = null,
        IReadOnlyList<string>? expectedBridgeLogsBeforeClient = null,
        bool simulateUpdaterTargetActivation = false,
        bool useCustomOAuthApp = false,
        string model = ClientBehaviorSupport.LatestGpt,
        string? modelCatalogTemplateSlug = null,
        string? requiredListedModel = null,
        IReadOnlyList<string>? requiredListedReasoningEfforts = null,
        JsonArray? injectedItems = null,
        ServeScenario scenario = ServeScenario.Passthrough,
        string? resolvedModel = null,
        string? localAudioPath = null,
        string? bridgeBinaryDirectory = null)
    {
        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            scenario,
            BridgeBinaryDirectory: bridgeBinaryDirectory,
            ForceCapiForbiddenOnce: forceCapiForbiddenOnce,
            CredentialSourceDirectory: credentialSourceDirectory,
            CredentialStagingMode: credentialStagingMode,
            SimulateUpdaterTargetActivation: simulateUpdaterTargetActivation,
            UseCustomOAuthApp: useCustomOAuthApp));
        _output.WriteLine($"bridge up at {bridge.BaseUrl} (trace: {bridge.TraceDir})");

        if (expectedBridgeLogsBeforeClient is not null)
        {
            await WaitForBridgeLogsAsync(
                bridge,
                expectedBridgeLogsBeforeClient,
                TimeSpan.FromSeconds(10));
        }

        // Disposable work dir so codex's file-writing tools mutate a throwaway dir, never
        // the test runner's checkout.
        using var work = ClientBehaviorSupport.NewWorkDir(caseId);
        using var codexHome = ClientBehaviorSupport.NewWorkDir(caseId + "-home");

        var result = await CodexAppServerProcess.RunAsync(new CodexAppServerInvocation(
            BridgeBaseUrl: bridge.BaseUrl,
            Prompt: prompt,
            Model: model,
            Timeout: TimeSpan.FromMinutes(6),
            CodexHome: codexHome.Path,
            WorkingDirectory: work.Path,
            ExpectedCodexVersion: expectedCodexVersion,
            ModelReasoningEffort: modelReasoningEffort,
            ModelReasoningSummary: modelReasoningSummary,
            ModelCatalogTemplateSlug: modelCatalogTemplateSlug,
            RequiredListedModel: requiredListedModel,
            RequiredListedReasoningEfforts: requiredListedReasoningEfforts,
            InjectedItems: injectedItems,
            LocalAudioPath: localAudioPath));

        _output.WriteLine($"codex.exe exit={result.ExitCode} duration={result.Duration}");
        _output.WriteLine($"dispatch log={result.DispatchLogPath} thread={result.ThreadId} window=[{result.StartedUnixSeconds},{result.EndedUnixSeconds}]");

        var manifestPath = BehaviorRun.Write(
            new BehaviorManifest(
                CaseId: caseId,
                Client: "codex",
                Route: "/codex",
                Model: model,
                Scenario: scenario,
                ClientExitCode: result.ExitCode,
                DurationSeconds: result.Duration.TotalSeconds,
                TraceDir: bridge.TraceDir,
                DispatchLogPath: result.DispatchLogPath,
                DispatchSinceUnix: result.StartedUnixSeconds,
                DispatchUntilUnix: result.EndedUnixSeconds,
                Prompt: injectedItems is null
                    ? prompt
                    : prompt + "\n[injected items] " + injectedItems.ToJsonString(),
                DispatchThreadId: result.ThreadId,
                ForcedCapiForbiddenOperation: forceCapiForbiddenOnce,
                ResolvedModel: resolvedModel),
            result.Stdout, result.Stderr, ClientBehaviorSupport.Stamp(),
            out _, out _,
            bridgeLog: forceCapiForbiddenOnce is null
                    && expectedBridgeLogs is null
                    && expectedBridgeLogsBeforeClient is null
                ? null
                : bridge.StderrAll);

        _output.WriteLine($"[manifest] {manifestPath}");
        _output.WriteLine("[verdict] run `/real-client-verify`; it reads the isolated SQLite log for this exact thread.");

        if (forceCapiForbiddenOnce is not null)
        {
            Assert.Equal(1, CountOccurrences(
                bridge.StderrAll,
                "TEST ONLY: injected one-shot CAPI 403"));
            Assert.Equal(1, CountOccurrences(
                bridge.StderrAll,
                "rejected Copilot bearer status=403"));
            Assert.Equal(
                1,
                CountOccurrences(
                    bridge.StderrAll,
                    "Copilot bearer refresh trigger=copilot_403 outcome=success")
                + CountOccurrences(
                    bridge.StderrAll,
                    "Copilot direct lease trigger=copilot_403 outcome=success"));
            Assert.Equal(1, CountOccurrences(
                bridge.StderrAll,
                "authentication replay outcome=success"));
            Assert.DoesNotContain(
                "classification=policy_or_entitlement_after_auth_replay",
                bridge.StderrAll,
                StringComparison.Ordinal);
        }

        if (expectedBridgeLogs is not null)
        {
            foreach (var expectedBridgeLog in expectedBridgeLogs)
                Assert.Contains(expectedBridgeLog, bridge.StderrAll, StringComparison.Ordinal);
        }

        if (expectedBridgeLogsBeforeClient is not null)
        {
            foreach (var expectedBridgeLog in expectedBridgeLogsBeforeClient)
                Assert.Contains(expectedBridgeLog, bridge.StderrAll, StringComparison.Ordinal);
        }

        // Harness contract only. The skill owns the semantic SQLite verdict.
        ClientBehaviorSupport.AssertHarnessProducedEvidence(result.ExitCode, bridge.TraceDir, manifestPath);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var start = 0;
        while ((start = text.IndexOf(value, start, StringComparison.Ordinal)) >= 0)
        {
            count++;
            start += value.Length;
        }
        return count;
    }

    private static async Task WaitForBridgeLogsAsync(
        ServeHandle bridge,
        IReadOnlyList<string> expected,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var log = bridge.StderrAll;
            if (expected.All(item => log.Contains(item, StringComparison.Ordinal)))
                return;
            await Task.Delay(50);
        }

        throw new InvalidOperationException(
            "Bridge did not complete post-Ready authentication before the client started. "
            + $"Expected: {string.Join(" | ", expected)}\nStderr:\n{bridge.StderrAll}");
    }

    private async Task DriveLongContextCatalogCaseAsync(
        string caseId,
        string canary,
        bool forceModelsFailure)
    {
        const int paddingTokens = 285_000;
        var prompt =
            "Perform these steps with separate shell tool calls, in order. Do not fabricate output:\n" +
            "1. Run `echo first-long-context-line > codex_long_context_probe.txt`.\n" +
            $"2. Run `echo {canary} >> codex_long_context_probe.txt`.\n" +
            "3. Run `cat codex_long_context_probe.txt`, report its exact second line, and stop.\n" +
            "The following padding is inert reference text. Ignore it except for carrying it in active context:\n" +
            string.Concat(Enumerable.Repeat("a ", paddingTokens));

        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough,
            ForceModelsFailure: forceModelsFailure));
        _output.WriteLine($"bridge up at {bridge.BaseUrl} (trace: {bridge.TraceDir})");
        using var work = ClientBehaviorSupport.NewWorkDir(caseId);
        using var codexHome = ClientBehaviorSupport.NewWorkDir(caseId + "-home");

        var result = await CodexAppServerProcess.RunAsync(new CodexAppServerInvocation(
            BridgeBaseUrl: bridge.BaseUrl,
            Prompt: prompt,
            Model: ClientBehaviorSupport.LatestGpt,
            Timeout: TimeSpan.FromMinutes(12),
            CodexHome: codexHome.Path,
            WorkingDirectory: work.Path,
            ExpectedCodexVersion: ClientBehaviorSupport.CodexVersion));

        var manifestPath = BehaviorRun.Write(
            new BehaviorManifest(
                CaseId: caseId,
                Client: "codex",
                Route: "/codex",
                Model: ClientBehaviorSupport.LatestGpt,
                Scenario: ServeScenario.Passthrough,
                ClientExitCode: result.ExitCode,
                DurationSeconds: result.Duration.TotalSeconds,
                TraceDir: bridge.TraceDir,
                DispatchLogPath: result.DispatchLogPath,
                DispatchSinceUnix: result.StartedUnixSeconds,
                DispatchUntilUnix: result.EndedUnixSeconds,
                Prompt: $"[long prompt omitted from manifest: {paddingTokens} x 'a ' tokens] " +
                    $"models_failure={forceModelsFailure}, canary={canary}",
                DispatchThreadId: result.ThreadId),
            result.Stdout, result.Stderr, ClientBehaviorSupport.Stamp(), out _, out _);

        _output.WriteLine($"[manifest] {manifestPath}");
        ClientBehaviorSupport.AssertHarnessProducedEvidence(result.ExitCode, bridge.TraceDir, manifestPath);
    }

    private async Task DrivePersistentCatalogRunAsync(
        string caseId,
        string canary,
        string cacheDirectory,
        string codexHome,
        bool forceSourceFailure)
    {
        const int paddingTokens = 285_000;
        var prompt =
            "Perform these steps with separate shell tool calls, in order. Do not fabricate output:\n" +
            "1. Run `echo first-catalog-cache-line > codex_catalog_cache_probe.txt`.\n" +
            $"2. Run `echo {canary} >> codex_catalog_cache_probe.txt`.\n" +
            "3. Run `cat codex_catalog_cache_probe.txt`, report its exact second line, and stop.\n" +
            "The following padding is inert reference text. Ignore it except for carrying it in active context:\n" +
            string.Concat(Enumerable.Repeat("a ", paddingTokens));

        await using var bridge = await ServeProcess.StartAsync(new ServeInvocation(
            ServeScenario.Passthrough,
            CodexCatalogCacheDirectory: cacheDirectory,
            ForceCodexCatalogSourceFailure: forceSourceFailure));
        using var work = ClientBehaviorSupport.NewWorkDir(caseId);
        var result = await CodexAppServerProcess.RunAsync(new CodexAppServerInvocation(
            BridgeBaseUrl: bridge.BaseUrl,
            Prompt: prompt,
            Model: ClientBehaviorSupport.LatestGpt,
            Timeout: TimeSpan.FromMinutes(12),
            CodexHome: codexHome,
            WorkingDirectory: work.Path,
            ExpectedCodexVersion: ClientBehaviorSupport.CodexVersion));

        var manifestPath = BehaviorRun.Write(
            new BehaviorManifest(
                CaseId: caseId,
                Client: "codex",
                Route: "/codex",
                Model: ClientBehaviorSupport.LatestGpt,
                Scenario: ServeScenario.Passthrough,
                ClientExitCode: result.ExitCode,
                DurationSeconds: result.Duration.TotalSeconds,
                TraceDir: bridge.TraceDir,
                DispatchLogPath: result.DispatchLogPath,
                DispatchSinceUnix: result.StartedUnixSeconds,
                DispatchUntilUnix: result.EndedUnixSeconds,
                Prompt: $"[long prompt omitted: {paddingTokens} x 'a '] " +
                    $"forced_source_failure={forceSourceFailure}, canary={canary}",
                DispatchThreadId: result.ThreadId),
            result.Stdout,
            result.Stderr,
            ClientBehaviorSupport.Stamp(),
            out _,
            out _);

        _output.WriteLine($"[manifest] {manifestPath}");
        _output.WriteLine($"app-server user-agent={result.UserAgent}");
        _output.WriteLine($"dispatch thread={result.ThreadId}, turn status={result.TurnStatus}");
        ClientBehaviorSupport.AssertHarnessProducedEvidence(result.ExitCode, bridge.TraceDir, manifestPath);
    }

    private static void AgeDiskRecordBeyondSourceTtl(string path)
    {
        var record = File.ReadAllBytes(path);
        Assert.True(record.AsSpan(0, 8).SequenceEqual("CBCAT001"u8));
        var metadataLength = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(8, 4));
        var sourceLength = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(12, 4));
        var metadata = JsonNode.Parse(record.AsSpan(16, metadataLength))!.AsObject();
        var stale = DateTimeOffset.UtcNow.AddDays(-30).ToString("O");
        metadata["fetched_at_utc"] = stale;
        metadata["validated_at_utc"] = stale;
        var metadataBytes = System.Text.Encoding.UTF8.GetBytes(metadata.ToJsonString());
        var rewritten = new byte[16 + metadataBytes.Length + sourceLength];
        "CBCAT001"u8.CopyTo(rewritten);
        BinaryPrimitives.WriteInt32LittleEndian(rewritten.AsSpan(8, 4), metadataBytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(rewritten.AsSpan(12, 4), sourceLength);
        metadataBytes.CopyTo(rewritten.AsSpan(16));
        record.AsSpan(16 + metadataLength, sourceLength)
            .CopyTo(rewritten.AsSpan(16 + metadataBytes.Length));
        File.WriteAllBytes(path, rewritten);
    }

}
