using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Hosting.Options;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Anthropic.Errors;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Pipeline.Routing;
using Microsoft.Extensions.Options;

namespace CopilotBridge.Cli.Pipeline.Strategies.ChatCompletions;

internal sealed class CopilotChatCompletionsStrategy(
    ICopilotChatClient copilot,
    BridgeContext<MessagesRequest> context,
    RequestAudit audit,
    IOptions<UpstreamTimeoutOptions> timeouts) : IUpstreamStrategy<MessagesRequest>
{
    public string Name => "CopilotChatCompletions";

    public bool Matches(RouteTarget target) =>
        target is { Vendor: BackendVendor.CopilotOpenAi, ModelId: GeminiNeon.ModelId };

    public async Task ForwardAsync()
    {
        var codex = context.Request.Path.StartsWith("/codex/", StringComparison.OrdinalIgnoreCase);
        var output = context.Response;
        byte[] data;
        ChatToolCatalog tools;
        bool allowParallelTools;
        try
        {
            var request = ChatRequestBuilder.Build(context.Request.Body, codex);
            data = JsonSerializer.SerializeToUtf8Bytes(request.Body, JsonContext.Default.JsonObject);
            tools = request.Tools;
            allowParallelTools = request.Body["parallel_tool_calls"]?.GetValue<bool>() != false;
            output.OutboundEffortCoerced = request.Effort;
        }
        catch (ChatRequestException ex)
        {
            output.Status = 400;
            output.Mode = ResponseMode.Buffered;
            output.Headers["Content-Type"] = "application/json";
            output.BufferedBody = MakeError(400, ex.Message, codex);
            return;
        }

        if (audit.Enabled) output.UpstreamWireBody = data;
        var upstream = await copilot.PostChatCompletionsAsync(data, copilotHeaderOverrides: context.CopilotHeaderOverrides,
            ct: context.Ct);
        output.Status = (int)upstream.StatusCode;
        var contentType = upstream.Content.Headers.ContentType?.MediaType;
        output.Headers["Content-Type"] = contentType ?? "application/json";
        if (upstream.Headers.RetryAfter is { } retry)
            output.Headers["Retry-After"] = retry.ToString();

        var convert = new ChatResponse(context.Request.Body.Model, tools, codex, allowParallelTools);
        if (upstream.IsSuccessStatusCode && contentType == "text/event-stream")
        {
            output.Mode = ResponseMode.Streaming;
            output.RawUpstreamResponseCapture = audit.NewCapture();
            output.EventStream = RelayAsync(upstream, convert, output.RawUpstreamResponseCapture, context.Ct);
            return;
        }

        using (upstream)
        {
            output.Mode = ResponseMode.Buffered;
            var body = await upstream.Content.ReadAsByteArrayAsync(context.Ct);
            if (audit.Enabled) output.RawUpstreamResponseBody = body;
            if (!upstream.IsSuccessStatusCode)
            {
                if (codex) output.BufferedBody = body;
                else
                {
                    output.Headers["Content-Type"] = "application/json";
                    output.BufferedBody = MakeError(output.Status, ReadUpstreamMessage(body), codex: false);
                }
                return;
            }

            try
            {
                var item = JsonNode.Parse(body) as JsonObject
                    ?? throw new UpstreamResponseFailedException("invalid_neon_chat_completion");
                output.BufferedBody = JsonSerializer.SerializeToUtf8Bytes(
                    convert.ConvertBuffered(item), JsonContext.Default.JsonObject);
                output.Headers["Content-Type"] = "application/json";
            }
            catch (UpstreamResponseFailedException ex)
            {
                output.BufferedUpstreamFault = ex;
                output.BufferedBody = [];
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
            {
                output.BufferedUpstreamFault = new UpstreamResponseFailedException("invalid_neon_chat_completion");
                output.BufferedBody = [];
            }
        }
    }

    private async IAsyncEnumerable<SseItem<string>> RelayAsync(
        HttpResponseMessage upstream, ChatResponse convert, RawResponseCapture? capture,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using (upstream)
        {
            await using var source = await upstream.Content.ReadAsStreamAsync(ct);
            var stream = capture is null ? source : new TeeReadStream(source, capture);
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using var events = SseParser.Create(stream).EnumerateAsync(readCts.Token).GetAsyncEnumerator(readCts.Token);
            await using var reader = new StreamIdleReader(events, readCts,
                TimeSpan.FromSeconds(timeouts.Value.StreamIdleTimeoutSeconds),
                TimeSpan.FromSeconds(timeouts.Value.KeepAliveIntervalSeconds),
                trackDownstreamEmissions: true);
            var started = false;
            while (true)
            {
                var next = await reader.MoveNextAsync(ct);
                if (next == StreamReadOutcome.EndOfStream) break;
                if (next == StreamReadOutcome.KeepAliveDue)
                {
                    if (started)
                    {
                        yield return StreamKeepAlive.Ping();
                        reader.MarkDownstreamActivity();
                    }
                    continue;
                }
                using var translated = convert.Accept(events.Current.Data).GetEnumerator();
                while (MoveTranslatedFrame(translated))
                {
                    started = true;
                    yield return translated.Current;
                    reader.MarkDownstreamActivity();
                }
                if (convert.Completed) yield break;
                if (started && reader.TryReportKeepAlive())
                {
                    yield return StreamKeepAlive.Ping();
                    reader.MarkDownstreamActivity();
                }
            }
            throw new UpstreamResponseFailedException("incomplete_neon_chat_stream");
        }
    }

    private static bool MoveTranslatedFrame(IEnumerator<SseItem<string>> translated)
    {
        try
        {
            return translated.MoveNext();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new UpstreamResponseFailedException("invalid_neon_chat_completion");
        }
    }

    private static byte[] MakeError(int status, string message, bool codex)
    {
        var type = status switch
        {
            401 => "authentication_error",
            403 => "permission_error",
            404 => "not_found_error",
            429 => "rate_limit_error",
            >= 500 => "api_error",
            _ => "invalid_request_error",
        };
        var error = new ErrorBody { Type = type, Message = message };
        if (codex)
        {
            return JsonSerializer.SerializeToUtf8Bytes(new JsonObject
            {
                ["error"] = new JsonObject { ["type"] = error.Type, ["message"] = error.Message },
            }, JsonContext.Default.JsonObject);
        }
        return JsonSerializer.SerializeToUtf8Bytes(new ErrorResponse { Error = error }, JsonContext.Default.ErrorResponse);
    }

    private static string ReadUpstreamMessage(byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return ChatToolCatalog.ReadString(ChatToolCatalog.Get(json.RootElement, "error"), "message")
                ?? "Copilot rejected the Neon request.";
        }
        catch (JsonException)
        {
            return "Copilot rejected the Neon request.";
        }
    }
}
