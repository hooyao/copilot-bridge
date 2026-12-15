using System.Diagnostics;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Hosting.Logging;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Anthropic.Errors;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Models.Responses;
using CopilotBridge.Cli.Endpoints.ClaudeCode;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Adapters.Codex;
using CopilotBridge.Cli.Pipeline.Routing;
using CopilotBridge.Cli.Pipeline.Strategies;
using CopilotBridge.Cli.Pipeline.Strategies.Codex;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using CopilotBridge.Cli.Hosting.Options;

namespace CopilotBridge.Cli.Endpoints.Codex;

/// <summary>
/// <c>POST /codex/responses</c> — the Codex CLI's native endpoint. Reads a
/// Responses request, adapts to the shared Anthropic-shape IR (T1), runs the
/// SAME <see cref="Pipeline{MessagesRequest}"/> the <c>/cc</c> path uses (routing
/// sends gpt-* to the Codex/Responses strategy), then adapts the IR response back
/// to Responses (T4). Structurally parallel to
/// <c>ClaudeCodeMessagesEndpoint</c>, leaner: no count_tokens, no /models, no
/// Anthropic server-tool short-circuit. Path is <c>base_url + /responses</c>
/// (verified research §3.4), NOT <c>/codex/v1/...</c>.
/// </summary>
internal static class CodexResponsesEndpoint
{
    private const string ReasoningIncludedHeader = "X-Reasoning-Included";
    private const string ReasoningIncludedValue = "true";

    public static IEndpointRouteBuilder MapCodexResponses(this IEndpointRouteBuilder app)
    {
        app.MapPost(ProtocolPaths.OpenAi + ProtocolPaths.Responses, HandleAsync);
        app.MapPost(ProtocolPaths.LegacyOpenAi + ProtocolPaths.Responses, HandleAsync);
        return app;
    }

    public static async Task HandleAsync(
        HttpContext httpCtx,
        BridgeContext<MessagesRequest> bridgeCtx,
        IPipelineRunner<MessagesRequest> runner,
        Pipeline<MessagesRequest> pipeline,
        ResponsesToIrInboundAdapter inboundAdapter,
        IrToResponsesOutboundAdapter outboundAdapter,
        RequestSummaryLogger summaryLogger,
        RequestAudit audit,
        ILogger<CodexResponsesEndpointTag> endpointLog)
    {
        var ct = httpCtx.RequestAborted;
        var sw = Stopwatch.StartNew();
        var seq = BridgeIoSeq.Next();
        var traceId = BridgeIoSeq.BuildTraceId(seq, DateTime.UtcNow);
        // Correlate EVERY log line for this request with the trace id — the
        // enter/exit boundary lines below, the pipeline stages/detectors, and
        // the summary in finally: push the RAW id onto Serilog's LogContext as
        // "ReqTrace" (ReqTraceFormatEnricher renders it as "[<id>] "). Declared
        // at the top of the handler so the scope spans the enter log, the try,
        // AND the finally — a using-declaration disposes at method exit, so a
        // scope pushed inside the try would drop before finally's exit line.
        // Mirrors /cc.
        using var _traceScope = Serilog.Context.LogContext.PushProperty("ReqTrace", traceId);

        endpointLog.LogDebug("endpoint {Path}: enter remote={Remote}",
            httpCtx.Request.Path, httpCtx.Connection.RemoteIpAddress);

        var inboundHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in httpCtx.Request.Headers)
            inboundHeaders[h.Key] = h.Value.ToString();

        var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var responseStatus = StatusCodes.Status500InternalServerError;
        byte[] responseBody = [];
        var responseBodyLen = 0;
        List<CapturedSseEvent>? capturedEvents = null;
        string? endpointError = null;
        // Inbound body size, captured in the narrow read block below; reported on the
        // exit line in the finally (the raw bytes themselves do not outlive that block).
        var inboundLen = 0;

        string? upstreamUrl = null;
        Dictionary<string, string>? upstreamHeaders = null;
        byte[] upstreamBody = [];
        var upstreamBodyLen = 0;
        var upstreamStatus = 0;
        Dictionary<string, string>? upstreamResponseHeaders = null;
        // Pipeline response snapshot; the finally reads the raw upstream-resp bytes
        // off it (finalizing the streaming capture). Null if the pipeline threw.
        BridgeResponse? pipelineResponse = null;
        OpenAiPassthrough.RelayCapture? passthroughCapture = null;

        var summary = new RequestSummary { Kind = "responses" };

        try
        {
            ResponsesRequest? clientBody = null;
            byte[]? passthroughBody = null;
            // Narrow read scope: the pooled body is read, audited, and deserialized
            // here, then disposed at the block's close — so the (large-pool) buffer is
            // returned to the manager in the parse window, not pinned across the
            // pipeline + streaming relay. `inbound` is out of scope afterwards, so a
            // read of its Memory after dispose is a compile error, not a use-after-free.
            using (var inbound = await InboundBody.ReadPooledAsync(httpCtx.Request.Body, ct).ConfigureAwait(false))
            {
                inboundLen = inbound.Length;
                // Audit the raw inbound Codex request (pre-T1). RequestAudit copies the
                // view only when tracing is on, so off-trace there's no extra copy.
                audit.RecordInbound(seq, traceId, httpCtx.Request.Method,
                    httpCtx.Request.Path.Value ?? "", inboundHeaders, inbound.Memory);
                try
                {
                    if (OpenAiPassthroughModels.IsGrokRequest(inbound.Memory.Span))
                        passthroughBody = inbound.Memory.ToArray();
                    else
                        clientBody = JsonSerializer.Deserialize(inbound.Memory.Span, JsonContext.Default.ResponsesRequest);
                }
                catch (JsonException ex)
                {
                    endpointError = $"deserialize: {ex.Message}";
                    responseStatus = StatusCodes.Status400BadRequest;
                    httpCtx.Response.StatusCode = responseStatus;
                    await httpCtx.Response.WriteAsync($"invalid request body: {ex.Message}", ct);
                    return;
                }
            }
            // Grok has a transport-only contract. Preserve unknown items and
            // rejected tool fields ahead of all Codex translation and coercion.
            if (passthroughBody is not null)
            {
                var client = httpCtx.RequestServices.GetRequiredService<ICopilotClient>();
                var timeout = httpCtx.RequestServices.GetRequiredService<IOptions<UpstreamTimeoutOptions>>();
                summary.RequestedModel = summary.ResolvedModel = OpenAiPassthroughModels.Grok;
                summary.TargetEndpoint = upstreamUrl = ProtocolPaths.Responses;
                summary.TargetVendor = nameof(BackendVendor.CopilotResponses);
                upstreamBody = passthroughBody;
                upstreamBodyLen = passthroughBody.Length;
                if (audit.Enabled) upstreamHeaders = new();
                using var raw = await client.PostResponsesAsync(passthroughBody,
                    vision: OpenAiPassthrough.HasImageContent(passthroughBody, responses: true), ct: ct);
                responseStatus = upstreamStatus = (int)raw.StatusCode;
                summary.Streaming = raw.Content.Headers.ContentType?.MediaType == "text/event-stream";
                if (audit.Enabled) passthroughCapture = new();
                try
                {
                    await OpenAiPassthrough.RelayAsync(httpCtx, raw,
                        timeout.Value.StreamIdleTimeoutSeconds, passthroughCapture);
                }
                catch when (httpCtx.Response.HasStarted)
                {
                    // An interrupted raw stream has no translated failure event.
                    // Abort the transfer so clients cannot mistake it for clean EOF.
                    httpCtx.Abort();
                    throw;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    endpointError = summary.Error = ex.Message;
                    if (ex is UpstreamTimeoutException timeoutError)
                        summary.UpstreamTimeout = UpstreamTimeoutException.PhaseLabel(timeoutError.Phase);
                    responseBody = await OpenAiPassthrough.WriteTransportErrorAsync(httpCtx, ex);
                    responseBodyLen = responseBody.Length;
                    responseStatus = httpCtx.Response.StatusCode;
                }
                return;
            }
            if (clientBody is null)
            {
                endpointError = "deserialize: null";
                responseStatus = StatusCodes.Status400BadRequest;
                httpCtx.Response.StatusCode = responseStatus;
                return;
            }

            summary.RequestedModel = clientBody.Model;
            summary.ResolvedModel = clientBody.Model;
            summary.InboundEffort = clientBody.Reasoning?.Effort;
            summary.OutboundEffort = clientBody.Reasoning?.Effort;

            // T1: Responses → IR (Anthropic shape).
            var irBody = await inboundAdapter.AdaptAsync(clientBody, inboundHeaders, ct);

            // Populate the injected scoped context (created empty by DI; the same
            // instance the pipeline components resolved). The pipeline reads it in
            // RunAsync, strictly after this fill.
            bridgeCtx.Request = new BridgeRequest<MessagesRequest>
            {
                Method = httpCtx.Request.Method,
                Path = httpCtx.Request.Path.Value ?? "",
                Body = irBody,
                Headers = new Dictionary<string, string>(inboundHeaders, StringComparer.OrdinalIgnoreCase),
            };
            bridgeCtx.Response = new BridgeResponse();
            bridgeCtx.Ct = ct;
            bridgeCtx.TraceId = traceId;

            await runner.RunAsync(pipeline);

            summary.ResolvedModel = bridgeCtx.Request.Body.Model;
            // Prefer the effort actually written to the wire by T2 (per-model
            // coercion is NOT reflected on the IR body), falling back to the IR
            // body's effort when the strategy didn't set it (non-Responses path).
            // This makes the summary honest: effort=max→xhigh, not a bare max.
            summary.OutboundEffort = bridgeCtx.Response.OutboundEffortCoerced
                ?? bridgeCtx.Request.Body.OutputConfig?.Effort;
            summary.RequestMutationCodes = bridgeCtx.Response.RequestMutationCodes;
            summary.TargetVendor = bridgeCtx.Target?.Vendor.ToString();
            summary.TargetEndpoint = bridgeCtx.Target?.Endpoint;

            upstreamUrl = bridgeCtx.Target?.Endpoint;
            // Audit the exact bytes the Codex strategy POSTed upstream: T2 built a
            // Responses-shaped body and stashed it on Response.UpstreamWireBody when
            // tracing is on — the same array handed to the Copilot client, never a
            // re-serialized IR. Off-trace it's null and the finally's
            // RecordUpstreamRequest no-ops. Note: this is the upstream REQUEST body
            // only — the raw upstream SSE before T3 is captured via the tee, read in
            // finally through RawUpstreamRespBytesOrNull.
            upstreamBody = bridgeCtx.Response.UpstreamWireBody ?? [];
            upstreamBodyLen = upstreamBody.Length;
            upstreamHeaders = new Dictionary<string, string>(bridgeCtx.Request.Headers, StringComparer.OrdinalIgnoreCase);
            upstreamStatus = bridgeCtx.Response.Status;
            upstreamResponseHeaders = new Dictionary<string, string>(bridgeCtx.Response.Headers, StringComparer.OrdinalIgnoreCase);
            // Snapshot the response so the finally can read the raw upstream-resp
            // bytes (the streaming capture is filled by the relay loop below
            // before finally finalizes it).
            pipelineResponse = bridgeCtx.Response;

            if (bridgeCtx.Response.BufferedUpstreamFault is { } bufferedFault)
                throw bufferedFault;

            responseStatus = bridgeCtx.Response.Status;
            foreach (var (k, v) in bridgeCtx.Response.Headers)
                responseHeaders[k] = v;
            var shouldSignalReasoningIncluded = ShouldSignalReasoningIncluded(bridgeCtx);
            var reasoningIncludedSignaled = false;
            var contextFailure = default(SseItem<string>);
            var adaptContextFailure = bridgeCtx.Target is { } responseTarget
                && bridgeCtx.Response.BufferedBody is { } bufferedBody
                && NativeCodexContextWindowErrorAdapter.TryCreate(
                    bridgeCtx.Request.Path,
                    responseTarget.Vendor,
                    bridgeCtx.Response.Status,
                    clientBody.Stream == true,
                    bufferedBody,
                    bridgeCtx.Request.Body.Model,
                    out contextFailure);

            // The wire content type back to Codex is event-stream (streaming) or
            // json (buffered). Force event-stream on the streaming path.
            summary.Streaming = adaptContextFailure
                || bridgeCtx.Response.Mode == ResponseMode.Streaming;

            if (adaptContextFailure)
            {
                responseStatus = StatusCodes.Status200OK;
                responseHeaders.Remove("Content-Length");
                responseHeaders["Content-Type"] = "text/event-stream";
                httpCtx.Response.StatusCode = responseStatus;
                httpCtx.Response.ContentType = "text/event-stream";
                capturedEvents = audit.NewEventList();
                capturedEvents?.Add(new CapturedSseEvent(
                    contextFailure.EventType,
                    contextFailure.Data,
                    Filtered: false,
                    Injected: true));
                await WriteSseEventAsync(
                    httpCtx.Response,
                    contextFailure.EventType,
                    contextFailure.Data,
                    ct);
            }
            else if (bridgeCtx.Response.Mode == ResponseMode.Streaming && bridgeCtx.Response.EventStream is not null)
            {
                httpCtx.Response.StatusCode = responseStatus;
                httpCtx.Response.ContentType = "text/event-stream";
                // Only buffer per-event copies for the audit when tracing is on.
                capturedEvents = audit.NewEventList();
                // T4: IR (Anthropic) stream → Responses SSE back to Codex.
                var clientStream = outboundAdapter.AdaptStreamAsync(bridgeCtx.Response.EventStream, ct);
                await foreach (var evt in clientStream.WithCancellation(ct))
                {
                    if (shouldSignalReasoningIncluded && !reasoningIncludedSignaled)
                    {
                        SignalReasoningIncluded(httpCtx.Response, responseHeaders);
                        reasoningIncludedSignaled = true;
                    }
                    capturedEvents?.Add(new CapturedSseEvent(
                        evt.EventType,
                        evt.Data,
                        Filtered: false,
                        Injected: StreamKeepAlive.IsInjected(evt)));
                    await WriteSseEventAsync(httpCtx.Response, evt.EventType, evt.Data, ct);
                }
            }
            else if (bridgeCtx.Response.BufferedBody is not null)
            {
                httpCtx.Response.StatusCode = responseStatus;
                var outBody = await outboundAdapter.AdaptBufferedAsync(bridgeCtx.Response.BufferedBody, ct);
                if (shouldSignalReasoningIncluded)
                {
                    SignalReasoningIncluded(httpCtx.Response, responseHeaders);
                    reasoningIncludedSignaled = true;
                }
                responseBody = outBody;
                responseBodyLen = outBody.Length;
                if (responseHeaders.TryGetValue("Content-Type", out var ctype))
                    httpCtx.Response.ContentType = ctype;
                httpCtx.Response.ContentLength = outBody.Length;
                await httpCtx.Response.Body.WriteAsync(outBody, ct);
            }

            // A valid but bodyless 2xx still carries the accounting contract. This
            // runs only after all response translation completed successfully; any
            // pre-start exception skips here and enters a catch that removes a
            // partially-added signal before writing its non-2xx body.
            if (shouldSignalReasoningIncluded && !reasoningIncludedSignaled)
                SignalReasoningIncluded(httpCtx.Response, responseHeaders);

            // Copy the response-side detector flags off the context AFTER the stream
            // has drained (streaming sets them mid-relay) so the summary line reports
            // them. The shared pipeline runs the same detectors on the Codex path, so
            // a runaway, a leak, or a tool-input-invalid abort can trip here too.
            summary.ResponseLeakDetected = bridgeCtx.ResponseLeakDetected;
            summary.RunawayDetected = bridgeCtx.RunawayDetected;
            summary.ToolInputInvalidDetected = bridgeCtx.ToolInputInvalidDetected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            endpointError = "cancelled by client";
            summary.Error = "cancelled by client";
            endpointLog.LogDebug("endpoint cancelled by client");
            throw;
        }
        catch (UpstreamTimeoutException ex)
        {
            RemoveReasoningIncludedIfUnstarted(httpCtx.Response, responseHeaders);
            // First-byte timeouts arrive before any downstream bytes. Stream-idle
            // faults arrive here only after T4 emitted response.failed and rethrew;
            // the response-start check preserves the already-sent 200.
            var phase = UpstreamTimeoutException.PhaseLabel(ex.Phase);
            summary.UpstreamTimeout = phase;
            endpointError = ex.Message;
            summary.Error = $"{ex.GetType().Name}: {ex.Message}";
            endpointLog.LogWarning(
                "endpoint upstream-timeout: phase={Phase} type={ExceptionType} idle={IdleSeconds:0.#}s "
                + "(tune Pipeline:UpstreamTimeout)",
                phase, ex.GetType().Name, ex.Elapsed.TotalSeconds);
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status504GatewayTimeout;
                httpCtx.Response.StatusCode = responseStatus;
                await httpCtx.Response.WriteAsync(
                    $"upstream timed out waiting for first byte after {ex.Elapsed.TotalSeconds:0.#}s",
                    CancellationToken.None);
            }
            else responseStatus = httpCtx.Response.StatusCode;
        }
        catch (UpstreamResponseFailedException ex)
        {
            RemoveReasoningIncludedIfUnstarted(httpCtx.Response, responseHeaders);
            // T4 already wrote the single Responses-native response.failed before
            // rethrowing this bounded fault. Only account for it here.
            endpointError = ex.Message;
            summary.Error = $"{ex.GetType().Name}: {ex.Message}";
            endpointLog.LogWarning(
                "endpoint upstream-response-failed: type={ExceptionType} code={FailureCode}",
                ex.GetType().Name, ex.Code);
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status502BadGateway;
                httpCtx.Response.StatusCode = responseStatus;
                httpCtx.Response.ContentType = "application/json";
                using var buffer = new MemoryStream();
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", "resp_bridge");
                    writer.WriteString("object", "response");
                    writer.WriteString("status", "failed");
                    writer.WriteString("model", "unknown");
                    writer.WriteStartArray("output"); writer.WriteEndArray();
                    writer.WriteStartObject("error");
                    writer.WriteString("code", ex.Code);
                    writer.WriteString("message", ex.ClientMessage);
                    writer.WriteEndObject(); writer.WriteEndObject();
                }
                var bytes = buffer.ToArray();
                responseBody = bytes;
                responseBodyLen = bytes.Length;
                httpCtx.Response.ContentLength = bytes.Length;
                await httpCtx.Response.Body.WriteAsync(bytes, CancellationToken.None);
            }
            else responseStatus = httpCtx.Response.StatusCode;
        }
        catch (UnknownModelException ex)
        {
            RemoveReasoningIncludedIfUnstarted(httpCtx.Response, responseHeaders);
            endpointError = ex.Message;
            summary.Error = ex.Message;
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status400BadRequest;
                httpCtx.Response.StatusCode = responseStatus;
                httpCtx.Response.ContentType = "application/json";
                var error = new ErrorResponse { Error = new ErrorBody { Type = "invalid_request_error", Message = ex.Message } };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(error, JsonContext.Default.ErrorResponse);
                responseBody = bytes; responseBodyLen = bytes.Length;
                httpCtx.Response.ContentLength = bytes.Length;
                await httpCtx.Response.Body.WriteAsync(bytes, CancellationToken.None);
            }
        }
        catch (CodexBadRequestException ex)
        {
            RemoveReasoningIncludedIfUnstarted(httpCtx.Response, responseHeaders);
            // A client-side fault in the Codex request (e.g. malformed tool
            // arguments the model echoed back, surfaced by T1) — surface as 400
            // with an Anthropic-shape error envelope, NOT a 502. Mirrors the
            // UnknownModelException branch above.
            endpointError = ex.Message;
            summary.Error = ex.Message;
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status400BadRequest;
                httpCtx.Response.StatusCode = responseStatus;
                httpCtx.Response.ContentType = "application/json";
                var error = new ErrorResponse { Error = new ErrorBody { Type = "invalid_request_error", Message = ex.Message } };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(error, JsonContext.Default.ErrorResponse);
                responseBody = bytes; responseBodyLen = bytes.Length;
                httpCtx.Response.ContentLength = bytes.Length;
                await httpCtx.Response.Body.WriteAsync(bytes, CancellationToken.None);
            }
        }
        catch (Exception ex) when (Copilot.TransientUpstreamError.Is(ex))
        {
            RemoveReasoningIncludedIfUnstarted(httpCtx.Response, responseHeaders);
            endpointError = ex.Message;
            summary.Error = $"{ex.GetType().Name}: {ex.Message}";
            endpointLog.LogWarning("endpoint upstream-disconnect: {Type}: {Message}", ex.GetType().Name, ex.Message);
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status502BadGateway;
                httpCtx.Response.StatusCode = responseStatus;
                await httpCtx.Response.WriteAsync($"upstream disconnected: {ex.Message}", CancellationToken.None);
            }
            else responseStatus = httpCtx.Response.StatusCode;
        }
        catch (Exception ex)
        {
            RemoveReasoningIncludedIfUnstarted(httpCtx.Response, responseHeaders);
            endpointError = ex.Message;
            summary.Error = $"{ex.GetType().Name}: {ex.Message}";
            endpointLog.LogError(ex, "endpoint exception: {Type}: {Message}", ex.GetType().Name, ex.Message);
            if (!httpCtx.Response.HasStarted)
            {
                responseStatus = StatusCodes.Status502BadGateway;
                httpCtx.Response.StatusCode = responseStatus;
                await httpCtx.Response.WriteAsync($"upstream error: {ex.Message}", CancellationToken.None);
            }
            else responseStatus = httpCtx.Response.StatusCode;
        }
        finally
        {
            sw.Stop();
            summary.StatusCode = responseStatus;
            summary.DurationMs = sw.ElapsedMilliseconds;
            // Poisoned-context count is set by PoisonedContextScanStage during the
            // request pipeline (before the strategy), so copy it here in finally —
            // it survives even when a later stage or the strategy throws. 0 when the
            // scan stage is disabled or the pipeline never reached it.
            summary.PoisonedToolResults = bridgeCtx.PoisonedToolResults;
            summaryLogger.Log(summary);

            if (audit.Enabled && upstreamUrl is not null && upstreamHeaders is not null)
            {
                audit.RecordUpstreamRequest(seq, traceId, "POST", upstreamUrl, upstreamHeaders, upstreamBody, upstreamBodyLen);
                // Copilot's raw /responses wire bytes, pre-T3/T4 (buffered
                // pre-rewrite array, or the streaming tee finalized after the
                // relay loop). See BridgeResponse.RawUpstreamRespBytesOrNull —
                // reading it SEALS the streaming capture, so run once here after the
                // relay loop drained. Gated on audit.Enabled: audit-only work.
                var upstreamRespBody = pipelineResponse?.RawUpstreamRespBytesOrNull() ?? passthroughCapture?.Upstream.ToArray() ?? [];
                if (passthroughCapture is not null && responseBodyLen == 0)
                {
                    responseBody = upstreamRespBody;
                    responseBodyLen = passthroughCapture.Written;
                }
                audit.RecordUpstreamResponse(seq, traceId, upstreamStatus,
                    upstreamResponseHeaders ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    upstreamRespBody, upstreamRespBody.Length, error: endpointError);
            }

            audit.RecordInboundResponse(seq, traceId, responseStatus, responseHeaders,
                responseBody, responseBodyLen, events: capturedEvents, error: endpointError, durationMs: sw.ElapsedMilliseconds);

            endpointLog.LogDebug("endpoint exit duration_ms={Ms} body-bytes={Bytes}",
                sw.ElapsedMilliseconds, inboundLen);
        }
    }

    private static async Task WriteSseEventAsync(HttpResponse downstream, string? eventType, string data, CancellationToken ct)
    {
        var sb = new StringBuilder(data.Length + 64);
        if (!string.IsNullOrEmpty(eventType))
            sb.Append("event: ").Append(eventType).Append('\n');
        foreach (var line in data.Split('\n'))
            sb.Append("data: ").Append(line).Append('\n');
        sb.Append('\n');
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        await downstream.Body.WriteAsync(bytes, ct);
        await downstream.Body.FlushAsync(ct);
    }

    private static bool ShouldSignalReasoningIncluded(BridgeContext<MessagesRequest> ctx) =>
        ctx.Target?.Vendor == BackendVendor.CopilotResponses
        && ctx.Response.Status is >= StatusCodes.Status200OK and < StatusCodes.Status300MultipleChoices;

    private static void SignalReasoningIncluded(
        HttpResponse response,
        IDictionary<string, string> auditHeaders)
    {
        response.Headers[ReasoningIncludedHeader] = ReasoningIncludedValue;
        auditHeaders[ReasoningIncludedHeader] = ReasoningIncludedValue;
    }

    private static void RemoveReasoningIncludedIfUnstarted(
        HttpResponse response,
        IDictionary<string, string> auditHeaders)
    {
        if (response.HasStarted) return;
        response.Headers.Remove(ReasoningIncludedHeader);
        auditHeaders.Remove(ReasoningIncludedHeader);
    }
}

/// <summary>Marker type for the Codex endpoint's <c>ILogger</c> category.</summary>
internal sealed class CodexResponsesEndpointTag { }
