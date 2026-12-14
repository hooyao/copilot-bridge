using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Hosting.ClientConfig;

namespace CopilotBridge.Playground.Headless;

/// <summary>
/// Drives the real headless <c>codex app-server</c> over JSONL stdio. Unlike
/// <c>codex exec</c>, app-server starts Codex's SQLite tracing layer, so a behavior
/// verdict can be scoped to the exact returned thread id in <c>logs_2.sqlite</c>.
/// </summary>
internal sealed record CodexAppServerInvocation(
    string BridgeBaseUrl,
    string Prompt,
    string Model,
    string CodexHome,
    string WorkingDirectory,
    string ExpectedCodexVersion,
    TimeSpan? Timeout = null,
    string? ModelReasoningEffort = null,
    string? ModelReasoningSummary = null,
    string? FollowUpPrompt = null,
    long? ModelContextWindow = null,
    long? ModelAutoCompactTokenLimit = null,
    long? StreamIdleTimeoutMs = null,
    int? RequestMaxRetries = null,
    int? StreamMaxRetries = null,
    string? ModelCatalogTemplateSlug = null,
    string? RequiredListedModel = null,
    IReadOnlyList<string>? RequiredListedReasoningEfforts = null,
    JsonArray? InjectedItems = null,
    IReadOnlyList<string>? LocalImagePaths = null,
    bool EnableMultiAgent = false,
    bool UseSyntheticChatGptAuth = false,
    string? LocalAudioPath = null);

internal sealed record CodexAppServerResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    TimeSpan Duration,
    string DispatchLogPath,
    string ThreadId,
    string TurnStatus,
    string UserAgent,
    long StartedUnixSeconds,
    long EndedUnixSeconds);

internal static class CodexAppServerProcess
{
    public static async Task<CodexAppServerResult> RunAsync(
        CodexAppServerInvocation invocation,
        CancellationToken cancellationToken = default)
    {
        var codexExe = CodexProcess.ResolveCodexExe(invocation.ExpectedCodexVersion);
        Directory.CreateDirectory(invocation.CodexHome);
        var dispatchHome = Path.Combine(
            ServeProcess.EvidenceRoot(), "client-logs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dispatchHome);
        var dispatchLog = Path.Combine(dispatchHome, "logs_2.sqlite");

        var connection = new BridgeConnection(new Uri(invocation.BridgeBaseUrl).Port);
        string config;
        if (invocation.UseSyntheticChatGptAuth)
        {
            (config, _) = CodexConfigurator.BuildNativeImagesContent(null, connection);
            // The synthetic auth has no real ChatGPT apps backend; isolate those
            // services without changing the product's native-image config.
            config = config.Replace("enable_request_compression = false\n",
                "enable_request_compression = false\napps = false\nplugins = false\nremote_plugin = false\n", StringComparison.Ordinal);
        }
        else if (invocation.ModelCatalogTemplateSlug is { Length: > 0 } templateSlug)
        {
            // A local startup catalog must remain authoritative for this diagnostic
            // case. Command auth would fetch /codex/models after startup and replace
            // the alias with the public exact-version catalog that omits this id.
            config =
                "model_provider = \"copilot-bridge\"\n\n"
                + "[features]\n"
                + "multi_agent = false\n"
                + "tool_suggest = false\n"
                + "plugins = false\n"
                + "remote_plugin = false\n\n"
                + "[model_providers.copilot-bridge]\n"
                + "name = \"copilot-bridge\"\n"
                + $"base_url = \"{connection.CodexBaseUrl}\"\n"
                + "wire_api = \"responses\"\n"
                + "env_key = \"BRIDGE_DUMMY_KEY\"\n";
            var catalogPath = Path.Combine(invocation.CodexHome, "model-catalog.json");
            await WriteAliasedBundledModelCatalogAsync(
                codexExe,
                invocation.CodexHome,
                templateSlug,
                invocation.Model,
                catalogPath,
                cancellationToken);
            var tomlPath = Path.GetFullPath(catalogPath).Replace('\\', '/');
            config = $"model_catalog_json = \"{tomlPath}\"\n" + config;
        }
        else
        {
            (config, _) = CodexConfigurator.BuildContent(
                original: null,
                connection,
                CodexProviderAuthInvocation.ResolveCurrent());
        }
        if (invocation.UseSyntheticChatGptAuth)
        {
            config = "chatgpt_base_url = \"http://127.0.0.1:9\"\n" + config;
            static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var header = B64("{\"alg\":\"none\",\"typ\":\"JWT\"}");
            var payload = B64("{\"sub\":\"synthetic\",\"exp\":4102444800,\"https://api.openai.com/auth\":{\"chatgpt_account_id\":\"synthetic\",\"chatgpt_user_id\":\"synthetic\",\"chatgpt_plan_type\":\"plus\"}}");
            var syntheticToken = $"{header}.{payload}.signature";
            var authFile = new JsonObject
            {
                ["tokens"] = new JsonObject
                {
                    ["id_token"] = syntheticToken,
                    ["access_token"] = syntheticToken,
                    ["refresh_token"] = "synthetic",
                    ["account_id"] = "synthetic",
                },
                ["last_refresh"] = DateTimeOffset.UtcNow.ToString("O"),
            };
            await File.WriteAllTextAsync(Path.Combine(invocation.CodexHome, "auth.json"), authFile.ToJsonString(), cancellationToken);
        }
        if (invocation.StreamIdleTimeoutMs is not null
            || invocation.RequestMaxRetries is not null
            || invocation.StreamMaxRetries is not null)
        {
            const string wireLine = "wire_api = \"responses\"\n";
            var providerValues = new StringBuilder(wireLine);
            if (invocation.StreamIdleTimeoutMs is { } streamIdleTimeoutMs)
                providerValues.Append("stream_idle_timeout_ms = ").Append(streamIdleTimeoutMs).Append('\n');
            if (invocation.RequestMaxRetries is { } requestMaxRetries)
                providerValues.Append("request_max_retries = ").Append(requestMaxRetries).Append('\n');
            if (invocation.StreamMaxRetries is { } streamMaxRetries)
                providerValues.Append("stream_max_retries = ").Append(streamMaxRetries).Append('\n');
            var rewritten = config.Replace(
                wireLine,
                providerValues.ToString(),
                StringComparison.Ordinal);
            if (ReferenceEquals(rewritten, config) || rewritten == config)
                throw new InvalidOperationException(
                    "Could not inject the isolated Codex provider timeout/retry values.");
            config = rewritten;
        }
        File.WriteAllText(Path.Combine(invocation.CodexHome, "config.toml"), config);

        var start = new ProcessStartInfo
        {
            FileName = codexExe,
            WorkingDirectory = invocation.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // JSONL stdio starts at byte zero. Encoding.UTF8 emits a BOM through the
            // redirected StreamWriter, which app-server correctly rejects as invalid
            // JSON before the initialize request.
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (invocation.EnableMultiAgent)
        {
            start.ArgumentList.Add("--enable");
            start.ArgumentList.Add("multi_agent");
            start.ArgumentList.Add("--enable");
            start.ArgumentList.Add("multi_agent_v2");
        }
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--stdio");
        start.Environment["CODEX_HOME"] = invocation.CodexHome;
        start.Environment["CODEX_SQLITE_HOME"] = dispatchHome;
        start.Environment["BRIDGE_DUMMY_KEY"] = "dummy-bridge-bypass";
        if (invocation.UseSyntheticChatGptAuth)
            start.Environment.Remove("OPENAI_API_KEY");
        // Keep stderr bounded. The SQLite layer has its own TRACE target filter;
        // thread/delete below explicitly flushes that independent sink.
        start.Environment["RUST_LOG"] = "warn";
        start.Environment.Remove("CODEX_THREAD_ID");
        start.Environment.Remove("CODEX_INTERNAL_ORIGINATOR_OVERRIDE");

        using var process = new Process { StartInfo = start };
        var stopwatch = Stopwatch.StartNew();
        var startedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 2;
        process.Start();
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var stdout = new StringBuilder();
        var timeout = invocation.Timeout ?? TimeSpan.FromMinutes(12);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var token = timeoutSource.Token;

        try
        {
            await SendAsync(process, new JsonObject
            {
                ["method"] = "initialize",
                ["id"] = 1,
                ["params"] = new JsonObject
                {
                    // This reserved non-originating name leaves the real codex_cli_rs
                    // product/version prefix intact on /models while still completing
                    // the required app-server handshake.
                    ["clientInfo"] = new JsonObject
                    {
                        ["name"] = "codex_app_server_daemon",
                        ["title"] = "Copilot Bridge Behavior Harness",
                        ["version"] = "1.0.0",
                    },
                },
            }, token);
            var initialize = await ReadUntilAsync(process, stdout,
                message => ResponseId(message) == 1, token);
            var userAgent = initialize["result"]?["userAgent"]?.GetValue<string>()
                ?? throw new InvalidDataException("Codex initialize response did not include userAgent.");
            await SendAsync(process, new JsonObject { ["method"] = "initialized" }, token);

            if (invocation.RequiredListedModel is { Length: > 0 } requiredModel)
            {
                await SendAsync(process, new JsonObject
                {
                    ["method"] = "model/list",
                    ["id"] = 10_000,
                    ["params"] = new JsonObject { ["limit"] = 100 },
                }, token);
                var listing = await ReadUntilAsync(process, stdout,
                    message => ResponseId(message) == 10_000, token);
                var listed = listing["result"]?["data"]?.AsArray()
                    ?? throw new InvalidDataException("Codex model/list returned no data array: " + listing.ToJsonString());
                var listedModel = listed.SingleOrDefault(entry => string.Equals(
                    entry?["model"]?.GetValue<string>(), requiredModel, StringComparison.Ordinal));
                if (listedModel is null || listedModel["hidden"]?.GetValue<bool>() != false)
                    throw new InvalidDataException($"Codex model/list did not offer visible {requiredModel}.");
                if (invocation.RequiredListedReasoningEfforts is { } expectedEfforts)
                {
                    var offeredEfforts = listedModel["supportedReasoningEfforts"]?.AsArray()
                        .Select(level => level?["reasoningEffort"]?.GetValue<string>())
                        .ToArray()
                        ?? throw new InvalidDataException($"Codex model/list omitted {requiredModel} efforts.");
                    if (!offeredEfforts.SequenceEqual(expectedEfforts, StringComparer.Ordinal))
                        throw new InvalidDataException(
                            $"Codex model/list offered [{string.Join(", ", offeredEfforts)}] for {requiredModel}; "
                            + $"expected [{string.Join(", ", expectedEfforts)}].");
                }
            }

            var threadStartParams = new JsonObject
            {
                ["model"] = invocation.Model,
                ["modelProvider"] = invocation.UseSyntheticChatGptAuth
                    ? "copilot-bridge-native-images" : "copilot-bridge",
                ["cwd"] = Path.GetFullPath(invocation.WorkingDirectory),
                ["approvalPolicy"] = "never",
                ["sandbox"] = "danger-full-access",
            };
            JsonObject? configOverrides = null;
            if (invocation.ModelReasoningEffort is { Length: > 0 } reasoningEffort)
            {
                configOverrides ??= [];
                configOverrides["model_reasoning_effort"] = reasoningEffort;
            }
            if (invocation.ModelReasoningSummary is { Length: > 0 } reasoningSummary)
            {
                configOverrides ??= [];
                configOverrides["model_reasoning_summary"] = reasoningSummary;
            }
            if (invocation.ModelContextWindow is { } contextWindow)
            {
                configOverrides ??= [];
                configOverrides["model_context_window"] = contextWindow;
            }
            if (invocation.ModelAutoCompactTokenLimit is { } autoCompactTokenLimit)
            {
                configOverrides ??= [];
                configOverrides["model_auto_compact_token_limit"] = autoCompactTokenLimit;
            }
            if (configOverrides is not null)
                threadStartParams["config"] = configOverrides;
            await SendAsync(process, new JsonObject
            {
                ["method"] = "thread/start",
                ["id"] = 2,
                ["params"] = threadStartParams,
            }, token);
            var threadStart = await ReadUntilAsync(process, stdout,
                message => ResponseId(message) == 2, token);
            var threadId = threadStart["result"]?["thread"]?["id"]?.GetValue<string>()
                ?? throw new InvalidDataException("Codex thread/start response did not include thread.id.");
            if (invocation.ModelReasoningEffort is { Length: > 0 } expectedEffort)
            {
                var actualEffort = threadStart["result"]?["reasoningEffort"]?.GetValue<string>();
                if (!string.Equals(actualEffort, expectedEffort, StringComparison.Ordinal))
                    throw new InvalidDataException(
                        $"Codex thread/start reasoningEffort was '{actualEffort ?? "<null>"}', expected '{expectedEffort}'.");
            }

            var nextRequestId = 3;
            if (invocation.InjectedItems is { Count: > 0 } injectedItems)
            {
                var injectRequestId = nextRequestId++;
                await SendAsync(process, new JsonObject
                {
                    ["method"] = "thread/inject_items",
                    ["id"] = injectRequestId,
                    ["params"] = new JsonObject
                    {
                        ["threadId"] = threadId,
                        // A JsonNode may have only one parent. Clone the caller-owned
                        // array before attaching it to the JSON-RPC request.
                        ["items"] = injectedItems.DeepClone(),
                    },
                }, token);
                _ = await ReadUntilAsync(process, stdout,
                    message => ResponseId(message) == injectRequestId, token);
            }

            async Task<string> RunTurnAsync(
                int id, string prompt, IReadOnlyList<string>? localImagePaths = null, string? localAudioPath = null)
            {
                var input = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = prompt },
                };
                if (localImagePaths is not null)
                {
                    foreach (var path in localImagePaths)
                    {
                        // Native app-server input: Codex owns loading the image and
                        // constructing the model-visible Responses content.
                        // https://developers.openai.com/codex/app-server#turns
                        input.Add(new JsonObject
                        {
                            ["type"] = "localImage",
                            ["path"] = Path.GetFullPath(path, Path.GetFullPath(invocation.WorkingDirectory)),
                        });
                    }
                }
                if (localAudioPath is not null)
                    input.Add(new JsonObject { ["type"] = "localAudio", ["path"] = localAudioPath });

                await SendAsync(process, new JsonObject
                {
                    ["method"] = "turn/start",
                    ["id"] = id,
                    ["params"] = new JsonObject
                    {
                        ["threadId"] = threadId,
                        ["input"] = input,
                    },
                }, token);
                _ = await ReadUntilAsync(process, stdout,
                    message => ResponseId(message) == id, token);
                var completed = await ReadUntilAsync(process, stdout,
                    message => message["method"]?.GetValue<string>() == "turn/completed" &&
                        message["params"]?["threadId"]?.GetValue<string>() == threadId,
                    token);
                return completed["params"]?["turn"]?["status"]?.GetValue<string>()
                    ?? throw new InvalidDataException(
                        "Codex turn/completed notification did not include status.");
            }

            var turnStatus = await RunTurnAsync(
                nextRequestId++, invocation.Prompt, invocation.LocalImagePaths, invocation.LocalAudioPath);
            if (invocation.FollowUpPrompt is { Length: > 0 } followUpPrompt)
                turnStatus = await RunTurnAsync(nextRequestId, followUpPrompt);

            // app-server's log sink batches asynchronously, while an ordinary stdio
            // shutdown does not expose a flush handshake. thread/delete explicitly
            // flushes LogDbLayer before removing the thread. This thread and its home
            // are test-isolated, so use that lifecycle endpoint to make the client-owned
            // SQLite verdict complete before the process exits.
            const int cleanupRequestId = 1_000_000;
            await SendAsync(process, new JsonObject
            {
                ["method"] = "thread/delete",
                ["id"] = cleanupRequestId,
                ["params"] = new JsonObject { ["threadId"] = threadId },
            }, token);
            _ = await ReadUntilAsync(process, stdout,
                message => ResponseId(message) == cleanupRequestId, token);

            process.StandardInput.Close();
            var remaining = await process.StandardOutput.ReadToEndAsync(token);
            stdout.Append(remaining);
            if (!await WaitForExitAsync(process, TimeSpan.FromSeconds(30), token))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("codex app-server did not exit after stdin closed.");
            }
            var stderr = await stderrTask;
            stopwatch.Stop();
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            var endedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return new CodexAppServerResult(
                process.ExitCode,
                stdout.ToString(),
                stderr,
                stopwatch.Elapsed,
                dispatchLog,
                threadId,
                turnStatus,
                userAgent,
                startedUnix,
                endedUnix);
        }
        catch
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch { }
            throw;
        }
    }

    private static async Task SendAsync(Process process, JsonObject message, CancellationToken token)
    {
        await process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), token);
        await process.StandardInput.FlushAsync(token);
    }

    /// <summary>
    /// Builds a one-model startup catalog from the exact real client's bundled
    /// metadata, changing only the slug/display name. This lets a candidate model
    /// exercise a client tool mode that its own upstream-only id does not yet carry
    /// in OpenAI's public catalog; the model id on every request remains the target.
    /// </summary>
    private static async Task WriteAliasedBundledModelCatalogAsync(
        string codexExe,
        string codexHome,
        string templateSlug,
        string targetSlug,
        string destination,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            FileName = codexExe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Codex writes UTF-8 JSON. Windows' default console code page can
            // decode a Unicode citation marker across an escaped quote and
            // corrupt the bundled catalog before JsonNode sees it.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("debug");
        start.ArgumentList.Add("models");
        start.ArgumentList.Add("--bundled");
        start.Environment["CODEX_HOME"] = codexHome;
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Failed to start codex debug models.");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"codex debug models --bundled exited {process.ExitCode}: {error.Trim()}");

        var root = JsonNode.Parse(output)?.AsObject()
            ?? throw new InvalidDataException("Codex bundled catalog was not a JSON object.");
        var models = root["models"]?.AsArray()
            ?? throw new InvalidDataException("Codex bundled catalog had no models array.");
        var template = models.OfType<JsonObject>().SingleOrDefault(model =>
                string.Equals(model["slug"]?.GetValue<string>(), templateSlug, StringComparison.Ordinal))
            ?? throw new InvalidDataException(
                $"Codex bundled catalog had no template model {templateSlug}.");
        var target = (JsonObject)template.DeepClone();
        target["slug"] = targetSlug;
        target["display_name"] = targetSlug;
        var catalog = new JsonObject { ["models"] = new JsonArray(target) };
        File.WriteAllText(destination, catalog.ToJsonString());
    }

    private static async Task<JsonNode> ReadUntilAsync(
        Process process,
        StringBuilder captured,
        Func<JsonNode, bool> predicate,
        CancellationToken token)
    {
        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(token)
                ?? throw new EndOfStreamException("codex app-server stdout closed before the expected message.");
            captured.AppendLine(line);
            var message = JsonNode.Parse(line)
                ?? throw new InvalidDataException("codex app-server emitted an empty JSONL message.");
            if (message["error"] is not null && message["id"] is not null)
                throw new InvalidDataException($"codex app-server JSON-RPC error: {message["error"]}");
            if (predicate(message)) return message;
        }
    }

    private static int? ResponseId(JsonNode message) =>
        message["id"] is JsonValue id && id.TryGetValue<int>(out var value) ? value : null;

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout, CancellationToken token)
    {
        var wait = process.WaitForExitAsync(token);
        var completed = await Task.WhenAny(wait, Task.Delay(timeout, token));
        if (completed != wait) return false;
        await wait;
        return true;
    }
}
