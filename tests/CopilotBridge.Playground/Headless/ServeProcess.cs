using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Auth;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.GitHub;
using CopilotBridge.Update.Wire;

namespace CopilotBridge.Playground.Headless;

/// <summary>
/// Boots the bridge as a REAL subprocess — <c>copilot-bridge.exe serve --port N</c>
/// — the way a user runs it, so a behavior test exercises the actual CLI-arg /
/// <c>appsettings.json</c>-binding / routing-validation path (not an in-process
/// <see cref="BridgeFixture"/> that bypasses those layers). This is the deliberate
/// difference from the in-process fixture: the flywheel's whole point is that a
/// green bridge is not enough, so the bridge under test must be the one a user
/// actually starts.
/// </summary>
/// <remarks>
/// <para><b>Why a scratch base dir + in-place patch.</b> The bridge loads
/// <c>appsettings.json</c> from <see cref="AppContext.BaseDirectory"/> (the exe's own
/// directory), and there is no environment-variable knob to point it at a different
/// routing config: <c>WebApplication.CreateSlimBuilder</c> does register an env-var
/// source, but <c>BridgeConfigurationExtensions.AddBridgeAppSettings</c> re-layers the
/// rebased <c>appsettings.json</c> ON TOP of it, so the JSON always wins. To run a
/// scenario with a DIFFERENT routing config without mutating the checked-in
/// <c>src/CopilotBridge.Cli/appsettings.json</c>, we copy the build output into a
/// per-run scratch dir and <b>patch the copied appsettings in place</b> — flipping
/// <c>Tracing.Enabled</c> on and, for the cc-to-gpt scenario, promoting the bundled
/// <c>_Locations_disabled</c> route to active <c>Locations</c>, or retaining the
/// stock gpt-5.6-sol-to-Astra route. Patching the real file
/// (rather than shipping a hand-written duplicate) keeps the whole <c>Pipeline</c>
/// block — runaway/leak guards, detectors — byte-identical to production, so the
/// flywheel can never drift from what ships. Credentials are never inherited from the
/// build output: callers explicitly select a validated staging mode. Ordinary source
/// credentials are copied read-only. The forced-refresh v4 mode additionally requires
/// a dedicated single-use source marker so it cannot silently consume the rotating
/// refresh token used by the ordinary v4 success case.</para>
/// <para><b>Readiness.</b> Startup logs go to the console; Serilog routes everything
/// at/above Verbose to <b>stderr</b> (<c>SerilogBootstrapper</c> —
/// <c>standardErrorFromLevel: Verbose</c>), so we watch stderr for the "listening on
/// http://localhost:&lt;port&gt;" line. A startup failure (bad config, auth, port
/// clash) exits the process non-zero WITHOUT that line —
/// <c>FatalErrorHandler</c> skips its keypress pause when stdin is redirected, so the
/// subprocess never hangs.</para>
/// <para><b>Port.</b> Always an OS-assigned free loopback port, never 8765 (the
/// user's real bridge). Reserved via a transient socket bind, same technique as
/// <see cref="BridgeFixture"/>.</para>
/// </remarks>
internal sealed record ServeInvocation(
    ServeScenario Scenario,
    TimeSpan? ReadyTimeout = null,
    string? TestUpstreamBaseUrl = null,
    int? StreamIdleTimeoutSeconds = null,
    bool WholeResponseBuffering = false,
    int? KeepAliveIntervalSeconds = null,
    bool ForceModelsFailure = false,
    string? CodexCatalogCacheDirectory = null,
    int? LiveOverlayFailureCooldownSeconds = null,
    bool ForceCodexCatalogSourceFailure = false,
    bool ForceCodexCatalogSourceAbsent = false,
    ForcedCapiForbiddenOperation? ForceCapiForbiddenOnce = null,
    string? ClaudeSettingsPath = null,
    string? CodexConfigPath = null,
    string? ClaudeVersion = null,
    string? CredentialSourceDirectory = null,
    CredentialStagingMode CredentialStagingMode = CredentialStagingMode.LegacyRawMirror,
    string? WorkingDirectory = null,
    bool SimulateUpdaterTargetActivation = false,
    bool UseCustomOAuthApp = false,
    // Null leaves the packaged configuration unforced; false is an actual override.
    bool? PlaintextCollaboration = null,
    // Optional publish/release directory, copied into the same isolated subprocess.
    string? BridgeBinaryDirectory = null);

internal enum CredentialStagingMode
{
    LegacyRawMirror,
    PurposeBuiltDirectVersionTwo,
    PurposeBuiltPlaintextDirectVersionTwo,
    CopilotPluginVersionThree,
    CustomOAuthVersionFour,
    DisposableCustomOAuthVersionFourRecovery,
}

/// <summary>
/// The appsettings shape a behavior run needs. Each value is applied by patching the
/// copied production <c>appsettings.json</c> — so only the delta from production is
/// expressed here, and everything else (detectors, timeouts) stays as shipped.
/// </summary>
internal enum ServeScenario
{
    /// <summary>No routing rewrites (empty <c>Locations</c>), tracing on. Native /cc
    /// (Claude Code) and native /codex (Codex CLI) scenarios.</summary>
    Passthrough,

    /// <summary>The stock <c>gpt-5.6-sol → gpt-6-astra</c> Location remains
    /// active, tracing on. Used by the route-specific real Codex acceptance leg.</summary>
    Gpt56ToAstra,

    /// <summary>The <c>claude-opus-5.5 → gpt-5.6-sol</c> location active (promoted from
    /// the shipped <c>_Locations_disabled</c> example), tracing on. The CC→gpt leg.</summary>
    CcToGpt,

    /// <summary>CC→gpt routing plus a deterministic test upstream supplied by the
    /// caller. Used only by the path-exercising stream-fault behavior case.</summary>
    CcToGptFaultRecovery,

    /// <summary>CC→gpt routing against a deterministic test upstream that injects
    /// the confirmed context-window 400 and then serves compact recovery.</summary>
    CcToGptContextRecovery,

    /// <summary>Native /cc or /codex passthrough (no routing rewrites) against a
    /// deterministic test upstream supplied by the caller. Used by keepalive and
    /// client protocol probes that need an exact upstream wire shape.</summary>
    PassthroughTestUpstream,
}

internal enum ForcedCapiForbiddenOperation
{
    Responses,
    Messages,
}

/// <summary>
/// A running bridge subprocess. <see cref="BaseUrl"/> is the root (callers append
/// <c>/cc</c> or <c>/codex</c>); <see cref="TraceDir"/> is where the per-request
/// four-file audit is written (tracing is forced on in every scenario). Dispose to
/// stop the process and (best-effort) delete the scratch dir.
/// </summary>
internal sealed class ServeHandle : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _scratchDir;
    private readonly StringBuilder _stderrTail;
    private readonly StringBuilder _stderrAll;

    public string BaseUrl { get; }
    public string TraceDir { get; }
    internal string BridgeExecutable => Path.Combine(_scratchDir, "copilot-bridge.exe");

    /// <summary>The last slice of the subprocess's stderr — the startup banner and
    /// any fatal message. Surfaced so a thin actuator test can attach it on failure
    /// instead of the operator hunting the rolling log.</summary>
    public string StderrTail
    {
        get { lock (_stderrTail) return _stderrTail.ToString(); }
    }

    public string StderrAll
    {
        get { lock (_stderrAll) return _stderrAll.ToString(); }
    }

    internal ServeHandle(Process process, string scratchDir, string baseUrl, string traceDir,
        StringBuilder stderrTail, StringBuilder stderrAll)
    {
        _process = process;
        _scratchDir = scratchDir;
        BaseUrl = baseUrl;
        TraceDir = traceDir;
        _stderrTail = stderrTail;
        _stderrAll = stderrAll;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                // Kill bypasses the bridge's ProcessExit → Log.CloseAndFlush() →
                // BridgeIoSink.Dispose drain, so a hard kill can drop audit files still
                // queued in the sink's channel — losing the final tool-result/request
                // artifacts the verifier reads AFTER the test returns. The sink has no
                // external "flushed" signal, but it writes each audit as its own file, so
                // wait for the trace dir to QUIESCE (no new/changed *.json for a quiet
                // window) before killing — i.e. wait for the sink to finish. Bounded so a
                // silent bridge still tears down.
                //
                // The quiescence wait is a best-effort OPTIMIZATION for audit completeness,
                // NEVER a precondition for the kill: if it throws (e.g. Directory.GetFiles
                // races an evidence cleanup), swallow it HERE so the hard kill below still
                // runs — otherwise a poll failure would leak the bridge subprocess and lock
                // its scratch dir.
                try
                {
                    await WaitForTraceQuiescenceAsync(
                        quiet: TimeSpan.FromSeconds(2), deadline: TimeSpan.FromSeconds(15));
                }
                catch { /* best effort — never block the kill */ }

                _process.Kill(entireProcessTree: true);
                await Task.Run(() => _process.WaitForExit(5000));
            }
        }
        catch { /* best effort */ }
        finally
        {
            _process.Dispose();
        }

        try
        {
            lock (_stderrAll)
                File.WriteAllText(Path.Combine(TraceDir, "bridge.stderr.txt"), _stderrAll.ToString());
        }
        catch { /* best effort evidence persistence */ }

        // Best-effort scratch cleanup. A locked log/trace file (still-flushing sink)
        // must not fail the test — the OS temp dir is reclaimed anyway.
        try { Directory.Delete(_scratchDir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// Wait until the trace dir stops changing — the same total <c>*.json</c> count and
    /// latest write time observed across a <paramref name="quiet"/> window — so the audit
    /// sink's worker has drained everything the client produced before we hard-kill the
    /// bridge. Returns early once quiet, or when <paramref name="deadline"/> elapses.
    /// </summary>
    private async Task WaitForTraceQuiescenceAsync(TimeSpan quiet, TimeSpan deadline)
    {
        var end = DateTime.UtcNow + deadline;
        (int count, long ticks) Snapshot()
        {
            if (!Directory.Exists(TraceDir)) return (0, 0);
            var files = Directory.GetFiles(TraceDir, "*.json");
            long latest = 0;
            foreach (var f in files)
            {
                try { latest = Math.Max(latest, File.GetLastWriteTimeUtc(f).Ticks); }
                catch { /* file vanished mid-scan — ignore */ }
            }
            return (files.Length, latest);
        }

        var last = Snapshot();
        var stableSince = DateTime.UtcNow;
        while (DateTime.UtcNow < end)
        {
            await Task.Delay(250);
            var now = Snapshot();
            if (now != last) { last = now; stableSince = DateTime.UtcNow; continue; }
            if (DateTime.UtcNow - stableSince >= quiet) return; // quiet long enough → drained
        }
    }
}

internal static class ServeProcess
{
    internal const string DisposableCustomOAuthRecoveryMarkerFileName =
        ".copilot-bridge-disposable-v4-recovery";
    internal const string DisposableCustomOAuthRecoveryMarkerContents =
        "single-use custom OAuth recovery credential";

    /// <summary>
    /// Copy the bridge build output to a scratch dir, patch the copied appsettings for
    /// the scenario, and launch <c>copilot-bridge.exe serve --port &lt;free&gt;</c>.
    /// Returns once the process logs it is listening. Throws
    /// <see cref="ServeStartupException"/> (with the captured stderr) if it exits or
    /// times out before then — so a caller sees the bridge's own fatal message, not a
    /// bare timeout.
    /// </summary>
    public static async Task<ServeHandle> StartAsync(ServeInvocation inv, CancellationToken ct = default)
    {
        var buildOutputDir = inv.BridgeBinaryDirectory is { } selectedDirectory
            ? Path.GetFullPath(selectedDirectory) : LocateBuildOutputDir();
        var exe = Path.Combine(buildOutputDir, "copilot-bridge.exe");
        if (!File.Exists(exe))
            throw new FileNotFoundException(
                $"Bridge exe not found at {exe}. Build src/CopilotBridge.Cli first (dotnet build).");

        // Per-run scratch base dir = a copy of the build output. AppContext.BaseDirectory
        // then points here, so the real src/CopilotBridge.Cli/appsettings.json is never
        // touched — we patch the COPY.
        var scratchDir = Path.Combine(
            Path.GetTempPath(), "cbridge-serve-" + Guid.NewGuid().ToString("N"));

        // Trace to a STABLE dir OUTSIDE the scratch tree so the four-file audit — the
        // agent's evidence — survives this handle disposing the scratch dir when the
        // bridge stops. Lives under the solution's test output, one dir per run.
        var traceDir = Path.Combine(EvidenceRoot(), "serve-" + Guid.NewGuid().ToString("N"));

        // Everything from the copy onward can throw — CopyDirectory itself (an AV lock,
        // disk-full, a stale locked file), a drifted config (PatchAppSettings), a
        // locked/quarantined exe (proc.Start), a lost port race, the readiness wait
        // timing out, OR the CALLER's ct cancelling. Any of those must clean up the
        // scratch dir, the (empty) trace dir, and a half-started process — otherwise a
        // cancelled or failed start leaks a partial scratch dir, an orphaned bridge
        // (holding its port), and temp dirs. So run the whole copy+setup+wait under one
        // guard.
        Process? proc = null;
        CancellationTokenSource? updateReadyCaptureCts = null;
        try
        {
            CopyDirectory(buildOutputDir, scratchDir);
            var credentialSourceDirectory = inv.CredentialSourceDirectory
                ?? Environment.GetEnvironmentVariable(
                    "COPILOT_BRIDGE_TEST_CREDENTIAL_SOURCE_DIRECTORY");
            if (!string.IsNullOrWhiteSpace(credentialSourceDirectory))
            {
                StageExplicitCredential(
                    credentialSourceDirectory,
                    scratchDir,
                    inv.CredentialStagingMode);
            }
            Directory.CreateDirectory(traceDir);
            PatchAppSettings(
                Path.Combine(scratchDir, "appsettings.json"),
                inv.Scenario,
                traceDir,
                inv.StreamIdleTimeoutSeconds,
                inv.WholeResponseBuffering,
                inv.KeepAliveIntervalSeconds,
                inv.CodexCatalogCacheDirectory,
                inv.LiveOverlayFailureCooldownSeconds,
                inv.UseCustomOAuthApp,
                inv.PlaintextCollaboration);

            if (inv.CredentialStagingMode == CredentialStagingMode.PurposeBuiltPlaintextDirectVersionTwo)
            {
                var configPath = Path.Combine(scratchDir, "appsettings.json");
                var config = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
                config["Authentication"]!.AsObject()["EncryptCredentials"] = false;
                File.WriteAllText(configPath, config.ToJsonString());
            }

            var scratchExe = Path.Combine(scratchDir, "copilot-bridge.exe");
            var port = GetFreeLoopbackPort();
            var baseUrl = $"http://localhost:{port}";

            var psi = new ProcessStartInfo
            {
                FileName = scratchExe,
                WorkingDirectory = inv.WorkingDirectory ?? scratchDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true, // redirected stdin → FatalErrorHandler skips its keypress pause
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("serve");
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(port.ToString());
            if (inv.TestUpstreamBaseUrl is not null)
            {
                // Inspect the CLI build we actually selected, not the playground
                // assembly's compile symbol: LocateBuildOutputDir may fall back
                // across configurations. Only a Debug CLI contains the override.
                var selectedConfiguration = Directory.GetParent(buildOutputDir)?.Name;
                if (!string.Equals(selectedConfiguration, "Debug", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Deterministic test upstream overrides require a Debug bridge build; "
                        + $"selected '{selectedConfiguration ?? "unknown"}' output and refusing to run "
                        + "the fault-recovery scenario against live Copilot.");
                psi.Environment["COPILOT_BRIDGE_TEST_UPSTREAM_BASE_URL"] = inv.TestUpstreamBaseUrl;
            }
            if (inv.ClaudeSettingsPath is not null)
                psi.Environment["COPILOT_BRIDGE_TEST_CLAUDE_SETTINGS_PATH"] = inv.ClaudeSettingsPath;
            if (inv.CodexConfigPath is not null)
                psi.Environment["COPILOT_BRIDGE_TEST_CODEX_CONFIG_PATH"] = inv.CodexConfigPath;
            if (inv.ClaudeVersion is not null)
                psi.Environment["COPILOT_BRIDGE_TEST_CLAUDE_VERSION"] = inv.ClaudeVersion;
            if (inv.ForceModelsFailure)
            {
                var selectedConfiguration = Directory.GetParent(buildOutputDir)?.Name;
                if (!string.Equals(selectedConfiguration, "Debug", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Forced Copilot /models failure requires a Debug bridge build; "
                        + $"selected '{selectedConfiguration ?? "unknown"}' output and refusing to "
                        + "claim failure-fallback coverage without the Debug-only seam.");
                psi.Environment["COPILOT_BRIDGE_TEST_FAIL_MODELS"] = "1";
            }
            if (inv.ForceCodexCatalogSourceFailure)
            {
                var selectedConfiguration = Directory.GetParent(buildOutputDir)?.Name;
                if (!string.Equals(selectedConfiguration, "Debug", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Forced Codex catalog source failure requires a Debug bridge build; "
                        + $"selected '{selectedConfiguration ?? "unknown"}' output.");
                psi.Environment["COPILOT_BRIDGE_TEST_FAIL_CODEX_CATALOG_SOURCE"] = "1";
            }
            if (inv.ForceCodexCatalogSourceAbsent)
            {
                var selectedConfiguration = Directory.GetParent(buildOutputDir)?.Name;
                if (!string.Equals(selectedConfiguration, "Debug", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Forced Codex catalog source absence requires a Debug bridge build; "
                        + $"selected '{selectedConfiguration ?? "unknown"}' output.");
                psi.Environment["COPILOT_BRIDGE_TEST_ABSENT_CODEX_CATALOG_SOURCE"] = "1";
            }
            if (inv.ForceCapiForbiddenOnce is { } forbiddenOperation)
            {
                var selectedConfiguration = Directory.GetParent(buildOutputDir)?.Name;
                if (!string.Equals(selectedConfiguration, "Debug", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Forced one-shot CAPI 403 requires a Debug bridge build; "
                        + $"selected '{selectedConfiguration ?? "unknown"}' output.");
                psi.Environment["COPILOT_BRIDGE_TEST_FORCE_CAPI_403_ONCE"] =
                    forbiddenOperation switch
                    {
                        ForcedCapiForbiddenOperation.Responses => "responses",
                        ForcedCapiForbiddenOperation.Messages => "messages",
                        _ => throw new ArgumentOutOfRangeException(nameof(forbiddenOperation)),
                    };
            }

            UpdateLaunchContext? simulatedUpdateContext = null;
            Task<string?>? simulatedUpdateReady = null;
            if (inv.SimulateUpdaterTargetActivation)
            {
                var attemptId = "behavior" + Guid.NewGuid().ToString("N")[..16];
                var capability = UpdateCapability.Create(attemptId, UpdateWire.RoleTarget);
                simulatedUpdateContext = new UpdateLaunchContext(
                    attemptId,
                    UpdateWire.RoleTarget,
                    capability.PipeName,
                    capability.Token,
                    CopilotBridge.Cli.Hosting.ProductInfo.Version);
                simulatedUpdateContext.ApplyTo(psi.Environment);
                updateReadyCaptureCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                simulatedUpdateReady = UpdatePipeTransport.ServerReceiveLineAsync(
                    capability.PipeName,
                    TimeSpan.FromSeconds(30),
                    updateReadyCaptureCts.Token);
            }

            proc = new Process { StartInfo = psi };
            var stderrTail = new StringBuilder();
            var stderrAll = new StringBuilder();
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyMarker = $"listening on http://localhost:{port}";

            // Serilog writes the readiness banner to stderr. Watch it line-by-line;
            // signal ready on the marker, and keep a bounded tail for diagnostics.
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (stderrTail)
                {
                    stderrTail.AppendLine(e.Data);
                    if (stderrTail.Length > 8192)
                        stderrTail.Remove(0, stderrTail.Length - 8192);
                }
                lock (stderrAll) stderrAll.AppendLine(e.Data);
                if (e.Data.Contains(readyMarker, StringComparison.Ordinal))
                    ready.TrySetResult(true);
            };
            // Drain stdout so the pipe buffer can't fill and stall the process.
            proc.OutputDataReceived += (_, _) => { };

            proc.EnableRaisingEvents = true;
            // The process exiting before "listening" means startup failed — unblock the
            // wait so we don't sit until the timeout on a dead process.
            proc.Exited += (_, _) => ready.TrySetResult(false);

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var timeout = inv.ReadyTimeout ?? TimeSpan.FromSeconds(90);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            bool becameReady;
            try
            {
                becameReady = await ready.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Our own readiness timeout (not the caller's ct). Kill + clean here so we
                // can attach the bridge's captured stderr; the outer catch handles ct.
                await KillQuietly(proc);
                TryDeleteDir(scratchDir);
                TryDeleteDir(traceDir);
                throw new ServeStartupException(
                    $"Bridge did not log '{readyMarker}' within {timeout}. Stderr:\n{Snapshot(stderrTail)}");
            }

            if (!becameReady)
            {
                // Process exited before readiness — surface its own fatal message. Drain
                // the async stderr first: after an exit, the buffered ErrorDataReceived
                // lines (which include the fatal banner) are only guaranteed flushed once
                // the parameterless WaitForExit() returns. Without this the exception can
                // carry an empty/truncated Stderr on the very path meant to diagnose it.
                try { proc.WaitForExit(); } catch { /* already gone */ }
                await KillQuietly(proc);
                TryDeleteDir(scratchDir);
                TryDeleteDir(traceDir);
                throw new ServeStartupException(
                    $"Bridge process exited (code {SafeExitCode(proc)}) before listening. Stderr:\n{Snapshot(stderrTail)}");
            }

            if (simulatedUpdateReady is not null && simulatedUpdateContext is not null)
            {
                var readyLine = await simulatedUpdateReady.ConfigureAwait(false);
                var readyMessage = readyLine is null
                    ? null
                    : UpdatePipeCodec.DecodeReady(readyLine);
                if (!UpdatePipeCodec.IsValidReady(
                        readyMessage,
                        simulatedUpdateContext.AttemptId,
                        simulatedUpdateContext.Role,
                        simulatedUpdateContext.Token,
                        proc.Id,
                        simulatedUpdateContext.ExpectedVersion))
                {
                    await KillQuietly(proc);
                    TryDeleteDir(scratchDir);
                    TryDeleteDir(traceDir);
                    throw new ServeStartupException(
                        "Updater-activation behavior scenario did not receive a valid "
                        + $"target Ready message. Stderr:\n{Snapshot(stderrTail)}");
                }
                updateReadyCaptureCts?.Dispose();
                updateReadyCaptureCts = null;
            }

            return new ServeHandle(proc, scratchDir, baseUrl, traceDir, stderrTail, stderrAll);
        }
        catch
        {
            updateReadyCaptureCts?.Cancel();
            updateReadyCaptureCts?.Dispose();
            // ANY abnormal exit before we handed ownership to a ServeHandle: the caller's
            // ct cancelling the readiness wait, PatchAppSettings throwing on a drifted
            // config (a ServeStartupException raised BEFORE proc exists — which an
            // `ex is not ServeStartupException` filter would wrongly let leak), a
            // locked/quarantined exe failing proc.Start, a lost port race, a failed
            // CopyDirectory. Clean up so we never leak an orphaned bridge (holding its
            // port) or temp dirs. The inner timeout/early-exit paths already delete before
            // throwing, so repeating the best-effort cleanup here is harmless (idempotent).
            if (proc is not null) await KillQuietly(proc);
            TryDeleteDir(scratchDir);
            TryDeleteDir(traceDir);
            throw;
        }
    }

    /// <summary>
    /// Patch the copied production <c>appsettings.json</c> to the scenario shape: force
    /// <c>Tracing.Enabled=true</c> always; make <c>Routing.Locations</c> match the
    /// scenario EXPLICITLY — empty for <see cref="ServeScenario.Passthrough"/>, the
    /// stock active route for <see cref="ServeScenario.Gpt56ToAstra"/>, or the promoted
    /// <c>_Locations_disabled</c> example for <see cref="ServeScenario.CcToGpt"/>.
    /// Everything else (the whole <c>Pipeline</c> block) is left exactly as production
    /// ships it, so a behavior run never drifts from the real detector/timeout config.
    /// Throws if the source shape the patch depends on is missing (a drifted appsettings
    /// should fail loudly, not silently run the wrong scenario).
    /// </summary>
    private static void PatchAppSettings(
        string path,
        ServeScenario scenario,
        string traceDir,
        int? streamIdleTimeoutSeconds,
        bool wholeResponseBuffering,
        int? keepAliveIntervalSeconds,
        string? codexCatalogCacheDirectory,
        int? liveOverlayFailureCooldownSeconds,
        bool useCustomOAuthApp,
        bool? plaintextCollaboration)
    {
        var root = JsonNode.Parse(File.ReadAllText(path))?.AsObject()
            ?? throw new ServeStartupException($"appsettings.json at {path} is not a JSON object.");

        // Tracing on, pointed at a stable absolute dir OUTSIDE the scratch tree — the
        // agent's verdict reads the four-file audit these produce, and it must outlive
        // the scratch dir this run deletes on stop.
        var tracing = root["Tracing"]?.AsObject()
            ?? throw new ServeStartupException("appsettings.json has no Tracing section to enable.");
        tracing["Enabled"] = true;
        tracing["Directory"] = traceDir;
        if (plaintextCollaboration is { } plaintextEnabled)
        {
            var collaboration = root["Codex"]?["PlaintextCollaboration"]?.AsObject()
                ?? throw new ServeStartupException("appsettings.json has no Codex.PlaintextCollaboration section.");
            collaboration["Enabled"] = plaintextEnabled;
        }

        if (useCustomOAuthApp)
        {
            var authentication = root["Authentication"]?.AsObject()
                ?? throw new ServeStartupException(
                    "appsettings.json has no Authentication section for custom OAuth.");
            authentication["UseCustomAppId"] = true;
        }

        if (codexCatalogCacheDirectory is not null
            || liveOverlayFailureCooldownSeconds is not null)
        {
            var catalog = root["Codex"]?["ModelCatalog"]?.AsObject()
                ?? throw new ServeStartupException("appsettings.json has no Codex.ModelCatalog section.");
            if (codexCatalogCacheDirectory is not null)
                catalog["CacheDirectory"] = Path.GetFullPath(codexCatalogCacheDirectory);
            if (liveOverlayFailureCooldownSeconds is not null)
            {
                catalog["LiveOverlayFailureCooldownSeconds"] =
                    liveOverlayFailureCooldownSeconds.Value;
            }
        }

        var routing = root["Routing"]?.AsObject()
            ?? throw new ServeStartupException("appsettings.json has no Routing section.");

        if (scenario is ServeScenario.CcToGpt
            or ServeScenario.CcToGptFaultRecovery
            or ServeScenario.CcToGptContextRecovery)
        {
            var disabled = routing["_Locations_disabled"]?.AsArray()
                ?? throw new ServeStartupException(
                    "CcToGpt scenario needs Routing._Locations_disabled (the claude-opus-5.5 → "
                    + "gpt-5.6-sol example) in appsettings.json, but it is absent — the shipped "
                    + "config drifted. Restore the disabled example or update the scenario.");
            // Move the disabled example into the active Locations slot (deep-clone so
            // we don't share nodes across the tree).
            routing["Locations"] = JsonNode.Parse(disabled.ToJsonString());
        }
        else if (scenario is ServeScenario.Gpt56ToAstra)
        {
            var locations = routing["Locations"]?.AsArray()
                ?? throw new ServeStartupException(
                    "Gpt56ToAstra scenario needs the stock Routing.Locations array.");
            var hasExpectedRoute = locations.OfType<JsonObject>().Any(location =>
                string.Equals(
                    location["When"]?["Model"]?.GetValue<string>(),
                    "gpt-5.6-sol",
                    StringComparison.Ordinal) &&
                string.Equals(
                    location["Use"]?["Model"]?.GetValue<string>(),
                    "gpt-6-astra",
                    StringComparison.Ordinal));
            if (!hasExpectedRoute)
            {
                throw new ServeStartupException(
                    "Gpt56ToAstra scenario needs the stock gpt-5.6-sol → "
                    + "gpt-6-astra Location, but appsettings.json drifted.");
            }
            // Keep the copied stock Locations exactly as shipped.
        }
        else
        {
            // Passthrough: make the empty-Locations contract EXPLICIT rather than relying
            // on today's production file happening to ship an empty list. If a future
            // default/enabled route were added, native /cc and /codex behavior cases would
            // otherwise silently exercise that rewrite instead of true passthrough.
            routing["Locations"] = new JsonArray();
        }

        if (streamIdleTimeoutSeconds is not null || keepAliveIntervalSeconds is not null)
        {
            var upstreamTimeout = root["Pipeline"]?["UpstreamTimeout"]?.AsObject()
                ?? throw new ServeStartupException(
                    "appsettings.json has no Pipeline.UpstreamTimeout section.");
            if (streamIdleTimeoutSeconds is not null)
                upstreamTimeout["StreamIdleTimeoutSeconds"] = streamIdleTimeoutSeconds.Value;
            if (keepAliveIntervalSeconds is not null)
                upstreamTimeout["KeepAliveIntervalSeconds"] = keepAliveIntervalSeconds.Value;
        }

        if (wholeResponseBuffering)
        {
            var leakGuard = root["Pipeline"]?["Detectors"]?["ResponseLeakGuard"]?.AsObject()
                ?? throw new ServeStartupException(
                    "appsettings.json has no Pipeline.Detectors.ResponseLeakGuard section.");
            leakGuard["PreserveStream"] = false;
        }

        File.WriteAllText(path, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);

            // Never copy a credential implicitly from build output. An explicit
            // CredentialSourceDirectory stages one explicitly selected format separately
            // after this copy. Never stage legacy v2: its rotating refresh token is
            // single-use, and refreshing an independent copy would invalidate the source.
            var name = Path.GetFileName(file);
            if (CredentialStore.IsCredentialArtifactName(name))
                continue;

            // Skip the bridge's own runtime output subtrees if a prior JIT run left them
            // in the build dir: they're irrelevant to a fresh scenario run, they bloat the
            // copy, and — worse — a file under log/ or request-traces/ can be locked by a
            // bridge instance started from this same bin dir, which would make File.Copy
            // throw mid-copy. (The scenario's own trace dir is elsewhere, so nothing here
            // is needed.)
            var firstSeg = rel.Replace('\\', '/').Split('/', 2)[0];
            if (firstSeg is "log" or "logs" or "request-traces") continue;

            var target = Path.Combine(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    /// <summary>
    /// Walk up from the test bin dir to the bridge's build output
    /// (<c>src/CopilotBridge.Cli/bin/&lt;Config&gt;/net10.0/</c>). Prefers the config
    /// this test assembly was built in (Debug/Release) so we run a matching bridge
    /// build; falls back to whichever exists.
    /// </summary>
    private static string LocateBuildOutputDir()
    {
        var config =
#if DEBUG
            "Debug";
#else
            "Release";
#endif
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var cliBin = Path.Combine(dir.FullName, "src", "CopilotBridge.Cli", "bin");
            if (Directory.Exists(cliBin))
            {
                foreach (var cfg in new[] { config, "Release", "Debug" })
                {
                    var candidate = Path.Combine(cliBin, cfg, "net10.0");
                    if (File.Exists(Path.Combine(candidate, "copilot-bridge.exe")))
                        return candidate;
                }
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException(
            "Could not locate src/CopilotBridge.Cli/bin/<Config>/net10.0/copilot-bridge.exe. "
            + "Build the CLI project first.");
    }

    internal static void StageExplicitCredential(
        string sourceDirectory,
        string scratchDir,
        CredentialStagingMode mode)
    {
        var sourceRoot = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(sourceRoot))
        {
            throw new DirectoryNotFoundException(
                $"Credential source directory does not exist: {sourceRoot}");
        }

        switch (mode)
        {
            case CredentialStagingMode.LegacyRawMirror:
                CopyRequiredCredential(sourceRoot, scratchDir, "github_token.dat");
                return;
            case CredentialStagingMode.PurposeBuiltDirectVersionTwo:
                var unifiedPath = Path.Combine(sourceRoot, "github_credentials.dat");
                ValidatePurposeBuiltDirectCredential(unifiedPath);
                File.Copy(
                    unifiedPath,
                    Path.Combine(scratchDir, "github_credentials.dat"),
                    overwrite: false);
                var residualRaw = Path.Combine(sourceRoot, "github_token.dat");
                if (File.Exists(residualRaw))
                {
                    File.Copy(
                        residualRaw,
                        Path.Combine(scratchDir, "github_token.dat"),
                        overwrite: false);
                }
                return;
            case CredentialStagingMode.PurposeBuiltPlaintextDirectVersionTwo:
                var encryptedPath = Path.Combine(sourceRoot, "github_credentials.dat");
                ValidatePurposeBuiltDirectCredential(encryptedPath);
                WritePlaintextDirectCredential(encryptedPath, scratchDir);
                return;
            case CredentialStagingMode.CopilotPluginVersionThree:
                var pluginPath = Path.Combine(sourceRoot, "github_credentials.dat");
                ValidateCopilotPluginCredential(pluginPath);
                File.Copy(
                    pluginPath,
                    Path.Combine(scratchDir, "github_credentials.dat"),
                    overwrite: false);
                return;
            case CredentialStagingMode.CustomOAuthVersionFour:
                var customPath = Path.Combine(sourceRoot, "github_credentials.dat");
                ValidateCustomOAuthCredential(customPath);
                File.Copy(
                    customPath,
                    Path.Combine(scratchDir, "github_credentials.dat"),
                    overwrite: false);
                return;
            case CredentialStagingMode.DisposableCustomOAuthVersionFourRecovery:
                ValidateDisposableCustomOAuthRecoverySource(sourceRoot);
                var recoveryPath = Path.Combine(sourceRoot, "github_credentials.dat");
                ValidateCustomOAuthCredential(recoveryPath);
                File.Copy(
                    recoveryPath,
                    Path.Combine(scratchDir, "github_credentials.dat"),
                    overwrite: false);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }
    }

    private static void CopyRequiredCredential(
        string sourceRoot,
        string scratchDir,
        string fileName)
    {
        var source = Path.Combine(sourceRoot, fileName);
        if (!File.Exists(source))
            throw new FileNotFoundException(
                $"Credential source directory has no required {fileName}.",
                source);
        File.Copy(source, Path.Combine(scratchDir, fileName), overwrite: false);
    }

    private static void WritePlaintextDirectCredential(string encryptedPath, string scratchDir)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Direct fixture staging requires Windows DPAPI.");
        // Only the previously validated, non-refreshable test credential is decoded.
        // No installed credential is rewritten or copied with a rotating token pair.
        var plaintext = ProtectedData.Unprotect(File.ReadAllBytes(encryptedPath),
            "copilot-bridge.github_token.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
        try
        {
            var record = JsonSerializer.Deserialize(plaintext, JsonContext.Default.CredentialFileRecord)!;
            new CredentialStore(scratchDir, protector: null).Save(record);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static void ValidatePurposeBuiltDirectCredential(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "Purpose-built direct credential staging currently requires Windows DPAPI.");
        if (!File.Exists(path))
            throw new FileNotFoundException(
                "Direct credential source has no github_credentials.dat.", path);

        var entropy = Encoding.UTF8.GetBytes("copilot-bridge.github_token.v1");
        var plaintext = ProtectedData.Unprotect(
            File.ReadAllBytes(path),
            entropy,
            DataProtectionScope.CurrentUser);
        try
        {
            var record = JsonSerializer.Deserialize(
                    plaintext, JsonContext.Default.CredentialFileRecord)
                ?? throw new InvalidOperationException(
                    "Direct credential source contains an empty unified record.");
            if (record.Version != CredentialFileRecord.GitHubCliOAuthVersion
                || string.IsNullOrWhiteSpace(record.AccessToken)
                || record.IsRefreshable)
            {
                throw new InvalidOperationException(
                    "Direct credential staging requires a purpose-built, non-refreshable "
                    + "version-2 github_credentials.dat; installed version-1 and "
                    + "refresh-bearing records cannot be copied.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static void ValidateCopilotPluginCredential(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "Copilot Plugin credential staging currently requires Windows DPAPI.");
        if (!File.Exists(path))
            throw new FileNotFoundException(
                "Copilot Plugin credential source has no github_credentials.dat.", path);

        var entropy = Encoding.UTF8.GetBytes("copilot-bridge.github_token.v1");
        var plaintext = ProtectedData.Unprotect(
            File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
        try
        {
            var record = JsonSerializer.Deserialize(
                    plaintext, JsonContext.Default.CredentialFileRecord)
                ?? throw new InvalidOperationException(
                    "Copilot Plugin credential source contains an empty record.");
            if (record.Version != CredentialFileRecord.CopilotPluginExplicitProviderVersion
                || string.IsNullOrWhiteSpace(record.AccessToken)
                || !string.Equals(
                    record.OAuthClientId,
                    GitHubOAuthProvider.CopilotPluginClientId,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Copilot Plugin staging requires a version-3 credential with the official OAuth client id.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static void ValidateCustomOAuthCredential(string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "Custom OAuth credential staging currently requires Windows DPAPI.");
        if (!File.Exists(path))
            throw new FileNotFoundException(
                "Custom OAuth credential source has no github_credentials.dat.", path);

        var entropy = Encoding.UTF8.GetBytes("copilot-bridge.github_token.v1");
        var plaintext = ProtectedData.Unprotect(
            File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
        try
        {
            var record = JsonSerializer.Deserialize(
                    plaintext, JsonContext.Default.CredentialFileRecord)
                ?? throw new InvalidOperationException(
                    "Custom OAuth credential source contains an empty record.");
            if (record.Version != CredentialFileRecord.CustomOAuthDirectVersion
                || string.IsNullOrWhiteSpace(record.AccessToken)
                || string.IsNullOrWhiteSpace(record.OAuthClientId)
                || !record.IsRefreshable
                || record.AccessTokenExpiresAt is not { } expiry
                || expiry <= DateTimeOffset.UtcNow.AddMinutes(30))
            {
                throw new InvalidOperationException(
                    "Custom OAuth staging requires a freshly authorized, refreshable "
                    + "version-4 github_credentials.dat whose access token remains valid "
                    + "for at least 30 minutes.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static void ValidateDisposableCustomOAuthRecoverySource(string sourceRoot)
    {
        var markerPath = Path.Combine(
            sourceRoot, DisposableCustomOAuthRecoveryMarkerFileName);
        if (!File.Exists(markerPath)
            || !string.Equals(
                File.ReadAllText(markerPath).Trim(),
                DisposableCustomOAuthRecoveryMarkerContents,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Forced-refresh custom OAuth staging requires a dedicated single-use "
                + $"credential directory containing {DisposableCustomOAuthRecoveryMarkerFileName} "
                + $"with the exact text '{DisposableCustomOAuthRecoveryMarkerContents}'. "
                + "Never point it at an installed bridge or the reusable B13 credential source.");
        }
    }

    internal static string LocateBridgeExecutable() =>
        Path.Combine(LocateBuildOutputDir(), "copilot-bridge.exe");

    /// <summary>
    /// Stable root for behavior-run evidence (bridge traces + run manifests), OUTSIDE
    /// any per-run scratch dir so it survives the bridge stopping. Under the repo at
    /// <c>&lt;repo&gt;/tests/behavior-runs/</c> (gitignored) when the repo is found;
    /// else the OS temp dir. The skill's verdict agent reads manifests from here.
    /// </summary>
    internal static string EvidenceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            // Repo root marker: a solution file (this repo ships CopilotBridge.slnx, the
            // XML solution format — NOT .sln) or a .git entry next to tests/. .git is a
            // DIRECTORY in a normal clone but a FILE in a git worktree, so accept either.
            var hasTests = Directory.Exists(Path.Combine(dir.FullName, "tests"));
            var hasSln = File.Exists(Path.Combine(dir.FullName, "CopilotBridge.slnx"))
                || File.Exists(Path.Combine(dir.FullName, "CopilotBridge.sln"));
            var gitPath = Path.Combine(dir.FullName, ".git");
            var hasGit = Directory.Exists(gitPath) || File.Exists(gitPath);
            if (hasTests && (hasSln || hasGit))
            {
                var root = Path.Combine(dir.FullName, "tests", "behavior-runs");
                Directory.CreateDirectory(root);
                return root;
            }
            dir = dir.Parent;
        }
        var fallback = Path.Combine(Path.GetTempPath(), "cbridge-behavior-runs");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static int GetFreeLoopbackPort()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (port != 8765) return port;
        }
        throw new InvalidOperationException("Could not allocate a scratch bridge port other than 8765.");
    }

    private static async Task KillQuietly(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                await Task.Run(() => proc.WaitForExit(5000));
            }
        }
        catch { /* best effort */ }
    }

    private static int SafeExitCode(Process proc)
    {
        try { return proc.HasExited ? proc.ExitCode : -1; }
        catch { return -1; }
    }

    private static string Snapshot(StringBuilder sb)
    {
        lock (sb) return sb.ToString();
    }

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>
/// Thrown when the bridge subprocess fails to reach its listening state, or the
/// scenario patch cannot be applied. Carries the captured stderr / reason so the
/// failure is diagnosable from the bridge's own message rather than a bare timeout.
/// </summary>
internal sealed class ServeStartupException : Exception
{
    public ServeStartupException(string message) : base(message) { }
}
