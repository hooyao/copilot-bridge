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

namespace CopilotBridge.Cli.Endpoints.Codex;

/// <summary>Native OpenAI wire formats with no Codex or Anthropic translation.</summary>
internal static class OpenAiPassthrough
{
    private static readonly Dictionary<string, string> NoHeaders = new();

    // Retain one copy of the upstream bytes. If a downstream write fails,
    // only its successfully written prefix belongs to the client audit.
    internal sealed class RelayCapture
    {
        public RawResponseCapture Upstream { get; } = new();
        public int Written { get; set; }
    }

    public static IEndpointRouteBuilder MapOpenAiPassthrough(this IEndpointRouteBuilder app)
    {
        foreach (var prefix in new[] { ProtocolPaths.OpenAi, ProtocolPaths.LegacyOpenAi })
        {
            app.MapPost(prefix + "/chat/completions", HandleAsync);
            app.MapPost(prefix + "/embeddings", HandleAsync);
        }
        return app;
    }

    internal static async Task HandleAsync(HttpContext context, CopilotClient client, RequestAudit audit,
        IOptions<UpstreamTimeoutOptions> timeout, ILogger<CopilotClient> log)
    {
        var ct = context.RequestAborted;
        var embeddings = context.Request.Path.Value!.TrimEnd('/').EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase);
        var path = embeddings ? "/embeddings" : "/chat/completions";
        var seq = audit.Enabled ? BridgeIoSeq.Next() : 0;
        var traceId = audit.Enabled ? BridgeIoSeq.BuildTraceId(seq, DateTime.UtcNow) : "";
        var capture = audit.Enabled ? new RelayCapture() : null;
        int? upstreamStatus = null;
        string? error = null;
        byte[]? localError = null;
        try
        {
            HttpResponseMessage upstream;
            using (var body = await InboundBody.ReadPooledAsync(context.Request.Body, ct))
            {
                if (audit.Enabled)
                {
                    var bytes = body.Memory.ToArray();
                    audit.RecordInbound(seq, traceId, "POST", context.Request.Path.Value!, NoHeaders, bytes);
                    audit.RecordUpstreamRequest(seq, traceId, "POST", path, NoHeaders, bytes, bytes.Length);
                }
                upstream = embeddings
                    ? await client.PostEmbeddingsAsync(body.Memory, ct)
                    : await client.PostChatCompletionsAsync(body.Memory,
                        vision: HasImageContent(body.Memory, responses: false), ct: ct);
            }

            using (upstream)
            {
                upstreamStatus = (int)upstream.StatusCode;
                await RelayAsync(context, upstream, timeout.Value.StreamIdleTimeoutSeconds, capture);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error = "cancelled by client";
            throw;
        }
        catch (BadHttpRequestException ex)
        {
            error = ex.Message;
            if (context.Response.HasStarted) { context.Abort(); return; }
            context.Response.StatusCode = ex.StatusCode;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            log.LogWarning(ex, "Upstream POST {Path} failed", path);
            if (context.Response.HasStarted) { context.Abort(); return; }
            localError = await WriteTransportErrorAsync(context, ex);
        }
        finally
        {
            if (capture is not null)
            {
                var bytes = capture.Upstream.ToArray();
                if (upstreamStatus is { } status)
                    audit.RecordUpstreamResponse(seq, traceId, status, NoHeaders, bytes, bytes.Length, error);
                var sent = localError ?? bytes;
                audit.RecordInboundResponse(seq, traceId, context.Response.StatusCode, NoHeaders,
                    sent, localError?.Length ?? capture.Written, error: error);
            }
        }
    }

    internal static async Task<byte[]> WriteTransportErrorAsync(HttpContext context, Exception error)
    {
        context.Response.Clear();
        context.Response.StatusCode = error is UpstreamTimeoutException ? 504 : 502;
        context.Response.ContentType = "application/json";
        var bytes = """{"error":{"message":"Upstream request failed","type":"upstream_error"}}"""u8.ToArray();
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
        return bytes;
    }

    // Inspect only content blocks. JsonDocument decodes escaped names and
    // discriminators without modifying the original bytes sent to Copilot.
    internal static bool HasImageContent(ReadOnlyMemory<byte> body, bool responses)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty(responses ? "input" : "messages", out var items)
                || items.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (HasImage(item, "content") || (responses && HasImage(item, "output")))
                    return true;
            }
            return false;
        }
        catch (JsonException)
        {
            // Leave validation and the original error response to Copilot.
            return false;
        }

        bool HasImage(JsonElement item, string field)
        {
            if (!item.TryGetProperty(field, out var parts) || parts.ValueKind != JsonValueKind.Array)
                return false;
            foreach (var part in parts.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String
                    && type.ValueEquals(responses ? "input_image" : "image_url"))
                    return true;
            return false;
        }
    }

    internal static async Task RelayAsync(HttpContext context, HttpResponseMessage upstream,
        int idleSeconds, RelayCapture? capture)
    {
        var ct = context.RequestAborted;
        var response = context.Response;
        response.StatusCode = (int)upstream.StatusCode;
        response.ContentType = upstream.Content.Headers.ContentType?.ToString() ?? "application/json";
        if (upstream.Headers.RetryAfter is { } retry) response.Headers.RetryAfter = retry.ToString();
        await using var source = await upstream.Content.ReadAsStreamAsync(ct);
        using var idle = idleSeconds > 0 ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                idle?.CancelAfter(TimeSpan.FromSeconds(idleSeconds));
                var count = await source.ReadAsync(buffer.AsMemory(), idle?.Token ?? ct);
                idle?.CancelAfter(Timeout.Infinite);
                if (count == 0) break;
                capture?.Upstream.Write(buffer.AsSpan(0, count));
                await response.Body.WriteAsync(buffer.AsMemory(0, count), ct);
                if (capture is not null) capture.Written += count;
                await response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) when (idle?.IsCancellationRequested == true && !ct.IsCancellationRequested)
        {
            throw new UpstreamTimeoutException(UpstreamTimeoutPhase.StreamIdle, TimeSpan.FromSeconds(idleSeconds));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
