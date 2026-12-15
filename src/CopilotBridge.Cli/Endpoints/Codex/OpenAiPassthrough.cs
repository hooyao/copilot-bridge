using System.Buffers;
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

    public static IEndpointRouteBuilder MapOpenAiPassthrough(this IEndpointRouteBuilder app)
    {
        foreach (var prefix in new[] { ProtocolPaths.OpenAi, ProtocolPaths.LegacyOpenAi })
        {
            app.MapPost(prefix + "/chat/completions", HandleAsync);
            app.MapPost(prefix + "/embeddings", HandleAsync);
        }
        return app;
    }

    private static async Task HandleAsync(HttpContext context, CopilotClient client, RequestAudit audit,
        IOptions<UpstreamTimeoutOptions> timeout, ILogger<CopilotClient> log)
    {
        var ct = context.RequestAborted;
        var embeddings = context.Request.Path.Value!.TrimEnd('/').EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase);
        var path = embeddings ? "/embeddings" : "/chat/completions";
        var seq = audit.Enabled ? BridgeIoSeq.Next() : 0;
        var traceId = audit.Enabled ? BridgeIoSeq.BuildTraceId(seq, DateTime.UtcNow) : "";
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
                        vision: body.Memory.Span.IndexOf("\"image_url\""u8) >= 0, ct: ct);
            }

            using (upstream)
            {
                var bytes = await RelayAsync(context, upstream, timeout.Value.StreamIdleTimeoutSeconds, audit.NewCapture());
                if (audit.Enabled)
                {
                    var status = (int)upstream.StatusCode;
                    audit.RecordUpstreamResponse(seq, traceId, status, NoHeaders, bytes, bytes.Length);
                    audit.RecordInboundResponse(seq, traceId, status, NoHeaders, bytes, bytes.Length);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (BadHttpRequestException ex) { context.Response.StatusCode = ex.StatusCode; }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Upstream POST {Path} failed", path);
            if (context.Response.HasStarted) { context.Abort(); return; }
            context.Response.Clear();
            context.Response.StatusCode = ex is UpstreamTimeoutException ? 504 : 502;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"error":{"message":"Upstream request failed","type":"upstream_error"}}""", ct);
        }
    }

    internal static async Task<byte[]> RelayAsync(HttpContext context, HttpResponseMessage upstream,
        int idleSeconds, RawResponseCapture? capture)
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
                capture?.Write(buffer.AsSpan(0, count));
                await response.Body.WriteAsync(buffer.AsMemory(0, count), ct);
                await response.Body.FlushAsync(ct);
            }
            return capture?.ToArray() ?? [];
        }
        catch (OperationCanceledException) when (idle?.IsCancellationRequested == true && !ct.IsCancellationRequested)
        {
            throw new UpstreamTimeoutException(UpstreamTimeoutPhase.StreamIdle, TimeSpan.FromSeconds(idleSeconds));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
