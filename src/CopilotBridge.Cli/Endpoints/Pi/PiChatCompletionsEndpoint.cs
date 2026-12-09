using System.Buffers;
using System.Text.Json;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Hosting.Logging;
using CopilotBridge.Cli.Hosting.Options;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CopilotBridge.Cli.Endpoints.Pi;

internal static class PiChatCompletionsEndpoint
{
    private const string Path = "/pi/v1/chat/completions";
    private const string UpstreamPath = "/chat/completions";
    private static readonly IReadOnlyDictionary<string, string> NoHeaders =
        new Dictionary<string, string>();

    public static IEndpointRouteBuilder MapPiChatCompletions(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, HandleAsync);
        return app;
    }

    internal static async Task HandleAsync(
        HttpContext context,
        ICopilotChatClient copilot,
        RequestAudit audit,
        IOptions<UpstreamTimeoutOptions> timeout,
        ILogger<PiChatCompletionsEndpointTag> log)
    {
        var ct = context.RequestAborted;
        var downstream = context.Response;
        var seq = audit.Enabled ? BridgeIoSeq.Next() : 0;
        var traceId = audit.Enabled ? BridgeIoSeq.BuildTraceId(seq, DateTime.UtcNow) : "";
        var capture = audit.NewCapture();
        int? upstreamStatus = null;
        try
        {
            HttpResponseMessage response;
            using (var inbound = await InboundBody.ReadPooledAsync(context.Request.Body, ct))
            {
                if (!IsNeonRequest(inbound.Memory))
                {
                    downstream.StatusCode = StatusCodes.Status400BadRequest;
                    downstream.ContentType = "application/json";
                    await downstream.WriteAsync(
                        """{"error":{"type":"invalid_request_error","message":"Expected a Chat Completions request with model gemini-4-neon and a messages array."}}""",
                        ct);
                    return;
                }

                if (audit.Enabled)
                {
                    var bytes = inbound.Memory.ToArray();
                    audit.RecordInbound(seq, traceId, "POST", Path, NoHeaders, bytes);
                    audit.RecordUpstreamRequest(seq, traceId, "POST", UpstreamPath, NoHeaders, bytes, bytes.Length);
                }

                response = await copilot.PostChatCompletionsAsync(inbound.Memory, ct: ct);
            }

            using (response)
            {
                upstreamStatus = (int)response.StatusCode;
                downstream.StatusCode = upstreamStatus.Value;
                downstream.ContentType = response.Content.Headers.ContentType?.ToString();
                if (response.Headers.RetryAfter is { } retry)
                    downstream.Headers.RetryAfter = retry.ToString();

                await using var source = await response.Content.ReadAsStreamAsync(ct);
                var stream = capture is null ? source : new TeeReadStream(source, capture);
                var idleSeconds = timeout.Value.StreamIdleTimeoutSeconds;
                var streaming = response.Content.Headers.ContentType?.MediaType == "text/event-stream";
                await RelayAsync(stream, downstream, streaming ? idleSeconds : 0, ct);
            }
        }
        catch (BadHttpRequestException ex) when (!downstream.HasStarted)
        {
            downstream.StatusCode = ex.StatusCode;
            downstream.ContentType = "application/json";
            await downstream.WriteAsync(
                """{"error":{"type":"invalid_request_error","message":"Unable to read the Chat Completions request."}}""", ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Pi Chat Completions upstream request failed");
            if (downstream.HasStarted)
            {
                context.Abort();
                return;
            }
            downstream.Clear();
            downstream.StatusCode = ex is UpstreamTimeoutException
                ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway;
            downstream.ContentType = "application/json";
            await downstream.WriteAsync(
                """{"error":{"type":"upstream_error","message":"Bridge could not complete the upstream Chat Completions request."}}""",
                ct);
        }
        finally
        {
            if (capture is not null && upstreamStatus is { } status)
            {
                var bytes = capture.ToArray();
                audit.RecordUpstreamResponse(seq, traceId, status, NoHeaders, bytes, bytes.Length);
            }
        }
    }

    private static bool IsNeonRequest(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var payload = JsonDocument.Parse(body);
            var root = payload.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("model", out var model)
                && model.ValueKind == JsonValueKind.String
                && model.ValueEquals(GeminiNeon.ModelId)
                && root.TryGetProperty("messages", out var messages)
                && messages.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task RelayAsync(
        Stream stream, HttpResponse downstream, int idleSeconds, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            var idle = TimeSpan.FromSeconds(idleSeconds);
            int count;
            while ((count = await ReadAsync(stream, buffer, idle, ct)) != 0)
            {
                await downstream.Body.WriteAsync(buffer.AsMemory(0, count), ct);
                await downstream.Body.FlushAsync(ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static async ValueTask<int> ReadAsync(
        Stream stream, Memory<byte> buffer, TimeSpan idle, CancellationToken ct)
    {
        if (idle <= TimeSpan.Zero)
            return await stream.ReadAsync(buffer, ct);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(idle);
        try
        {
            return await stream.ReadAsync(buffer, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new UpstreamTimeoutException(UpstreamTimeoutPhase.StreamIdle, idle);
        }
    }
}

internal sealed class PiChatCompletionsEndpointTag;
