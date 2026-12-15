using System.Net.ServerSentEvents;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Hosting.Logging;
using CopilotBridge.Cli.Hosting.Options;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Copilot;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Adapters.Gemini;
using CopilotBridge.Cli.Pipeline.Routing;
using CopilotBridge.Cli.Pipeline.Strategies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CopilotBridge.Cli.Endpoints.Gemini;

internal static class GeminiModelsEndpoint
{
    private const string ModelsPath = "/gemini/" + GeminiModels.NativeApiVersion + "/models";
    private const string CountPath = "/v1/messages/count_tokens";
    private const string InteractionsPath = "/interactions";
    private static readonly IReadOnlyDictionary<string, string> NoHeaders =
        new Dictionary<string, string>();

    public static IEndpointRouteBuilder MapGeminiModels(this IEndpointRouteBuilder app)
    {
        app.MapGet(ModelsPath, ListModelsAsync);
        app.MapGet(ModelsPath + "/{model}", GetModelAsync);
        app.MapPost(ModelsPath + "/{operation}", ExecuteAsync);
        return app;
    }

    private static async Task ListModelsAsync(HttpContext context, ICopilotClient copilot)
    {
        var models = await DiscoverAsync(context, copilot);
        if (models is null) return;
        var items = new JsonArray(models.Select(Describe).ToArray());
        await WriteJsonAsync(context.Response, new JsonObject { ["models"] = items }, context.RequestAborted);
    }

    private static async Task GetModelAsync(HttpContext context, string model, ICopilotClient copilot)
    {
        var ct = context.RequestAborted;
        if (!GeminiModels.IsKnown(model))
        {
            await WriteErrorAsync(context.Response, 404, "This Gemini model is unavailable.", ct);
            return;
        }
        var models = await DiscoverAsync(context, copilot);
        if (models is null) return;
        var discovered = models.FirstOrDefault(item => item.Id == model);
        if (discovered is null)
        {
            await WriteErrorAsync(context.Response, 404, "This Gemini model is unavailable.", ct);
            return;
        }
        await WriteJsonAsync(context.Response, Describe(discovered), ct);
    }

    private static async Task<IEnumerable<CopilotModel>?> DiscoverAsync(HttpContext context, ICopilotClient copilot)
    {
        var ct = context.RequestAborted;
        try
        {
            var models = await copilot.GetModelsAsync(ct);
            return models.Data.Where(GeminiModels.SupportsNativeGateway).DistinctBy(item => item.Id);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await WriteErrorAsync(context.Response, 503, "Copilot model discovery is unavailable.", ct);
            return null;
        }
    }

    private static JsonObject Describe(CopilotModel model)
    {
        var result = new JsonObject
        {
            ["name"] = "models/" + model.Id,
            ["displayName"] = model.Name ?? model.Id,
            ["supportedGenerationMethods"] = new JsonArray("generateContent", "countTokens"),
        };
        if (model.Capabilities?.Limits is { } limits)
        {
            if (limits.MaxPromptTokens is > 0) result["inputTokenLimit"] = limits.MaxPromptTokens.Value;
            if (limits.MaxOutputTokens is > 0) result["outputTokenLimit"] = limits.MaxOutputTokens.Value;
        }
        return result;
    }

    internal static async Task ExecuteAsync(
        HttpContext context,
        string operation,
        ICopilotChatClient copilot,
        ICopilotClient metadata,
        RequestAudit audit,
        IOptions<UpstreamTimeoutOptions> timeout,
        ILogger<GeminiModelsEndpointTag> log)
    {
        var ct = context.RequestAborted;
        var split = operation.IndexOf(':');
        var downstream = context.Response;
        if (split <= 0 || !GeminiModels.IsKnown(operation[..split]))
        {
            await WriteErrorAsync(downstream, 404, "This Gemini model is unavailable.", ct);
            return;
        }
        var model = operation[..split];
        var method = operation[(split + 1)..];
        var streaming = method == "streamGenerateContent";
        var count = method == "countTokens";
        if ((!streaming && !count && method != "generateContent")
            || (streaming && context.Request.Query["alt"] != "sse"))
        {
            await WriteErrorAsync(downstream, 400, "Unsupported Gemini operation. Streaming requires alt=sse.", ct);
            return;
        }

        var seq = audit.Enabled ? BridgeIoSeq.Next() : 0;
        var traceId = audit.Enabled ? BridgeIoSeq.BuildTraceId(seq, DateTime.UtcNow) : "";
        var capture = audit.NewCapture();
        int? upstreamStatus = null;
        try
        {
            byte[] outbound;
            bool includeThoughts;
            try
            {
                using var inbound = await InboundBody.ReadPooledAsync(context.Request.Body, ct);
                audit.RecordInbound(seq, traceId, "POST", context.Request.Path.Value ?? "", NoHeaders, inbound.Memory);
                var input = JsonNode.Parse(inbound.Memory.Span) as JsonObject
                    ?? throw new GeminiRequestException("Expected a JSON request object.");
                if (count && input["generateContentRequest"] is { } nested)
                {
                    if (input.Any(field => field.Key != "generateContentRequest" && field.Value is not null))
                        throw new GeminiRequestException("generateContentRequest must be the only input to countTokens.");
                    input = nested.AsObject();
                }
                var interaction = GeminiInteractionRequest.Build(input, model, streaming);
                includeThoughts = interaction["generation_config"]?["thinking_summaries"]?.GetValue<string>() == "auto";
                outbound = JsonSerializer.SerializeToUtf8Bytes(
                    count ? GeminiTokenCount.Build(interaction) : interaction, JsonContext.Default.JsonObject);
            }
            catch (GeminiRequestException ex)
            {
                await WriteErrorAsync(downstream, 400, ex.Message, ct);
                return;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                await WriteErrorAsync(downstream, 400, "Invalid Gemini request body.", ct);
                return;
            }

            audit.RecordUpstreamRequest(seq, traceId, "POST", count ? CountPath : InteractionsPath,
                NoHeaders, outbound, outbound.Length);
            using var upstream = count
                ? await metadata.PostCountTokensAsync(outbound, ct)
                : await copilot.PostInteractionsAsync(outbound, ct: ct);
            upstreamStatus = (int)upstream.StatusCode;
            if (!upstream.IsSuccessStatusCode)
            {
                var raw = await upstream.Content.ReadAsByteArrayAsync(ct);
                capture?.Write(raw);
                await WriteErrorAsync(downstream, upstreamStatus.Value, ReadUpstreamMessage(raw), ct);
                return;
            }
            if (streaming)
            {
                if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream")
                    throw new UpstreamResponseFailedException("expected_interactions_sse");
                await RelayAsync(upstream, downstream, capture, timeout.Value.StreamIdleTimeoutSeconds, model, includeThoughts, ct);
                return;
            }

            var body = await upstream.Content.ReadAsByteArrayAsync(ct);
            capture?.Write(body);
            var json = JsonNode.Parse(body) as JsonObject
                ?? throw new UpstreamResponseFailedException("invalid_interactions_json");
            var result = count
                ? new JsonObject
                {
                    ["totalTokens"] = json["input_tokens"]?.DeepClone()
                        ?? throw new UpstreamResponseFailedException("missing_input_tokens"),
                }
                : GeminiInteractionResponse.TranslateBuffered(json, model, includeThoughts);
            await WriteJsonAsync(downstream, result, ct);
        }
        catch (BadHttpRequestException ex) when (!downstream.HasStarted)
        {
            await WriteErrorAsync(downstream, ex.StatusCode, "Unable to read the Gemini request.", ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.LogWarning("Gemini operation {Operation} failed with {FailureType}", method, ex.GetType().Name);
            if (downstream.HasStarted)
            {
                context.Abort();
                return;
            }
            downstream.Clear();
            await WriteErrorAsync(downstream, ex is UpstreamTimeoutException ? 504 : 502,
                "Bridge could not complete the upstream Gemini request.", ct);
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

    private static async Task RelayAsync(HttpResponseMessage upstream, HttpResponse downstream,
        RawResponseCapture? capture, int idleSeconds, string model, bool includeThoughts, CancellationToken ct)
    {
        downstream.ContentType = "text/event-stream";
        downstream.Headers.CacheControl = "no-cache";
        await using var source = await upstream.Content.ReadAsStreamAsync(ct);
        var stream = capture is null ? source : new TeeReadStream(source, capture);
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var events = SseParser.Create(stream).EnumerateAsync(readCts.Token).GetAsyncEnumerator(readCts.Token);
        var reader = new StreamIdleReader(events, readCts, TimeSpan.FromSeconds(idleSeconds), TimeSpan.Zero);
        var response = new GeminiInteractionResponse(model, includeThoughts);
        while (await reader.MoveNextAsync(ct) == StreamReadOutcome.Event)
        {
            var data = events.Current.Data;
            if (data == "[DONE]") break;
            var item = JsonNode.Parse(data) as JsonObject
                ?? throw new UpstreamResponseFailedException("invalid_interactions_event");
            if (response.Accept(item) is not { } frame) continue;
            var serialized = JsonSerializer.Serialize(frame, JsonContext.Default.JsonObject);
            await downstream.WriteAsync($"data: {serialized}\n\n", ct);
            await downstream.Body.FlushAsync(ct);
            if (response.Completed) return;
        }
        if (!response.Completed)
            throw new UpstreamResponseFailedException("incomplete_interactions_stream");
    }

    private static Task WriteJsonAsync(HttpResponse response, JsonObject content, CancellationToken ct)
    {
        response.ContentType = "application/json";
        return JsonSerializer.SerializeAsync(response.Body, content, JsonContext.Default.JsonObject, ct);
    }

    private static Task WriteErrorAsync(HttpResponse response, int status, string message, CancellationToken ct)
    {
        response.StatusCode = status;
        return WriteJsonAsync(response, new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["code"] = status,
                ["message"] = message,
                ["status"] = status switch
                {
                    400 => "INVALID_ARGUMENT",
                    401 => "UNAUTHENTICATED",
                    403 => "PERMISSION_DENIED",
                    404 => "NOT_FOUND",
                    413 or 429 => "RESOURCE_EXHAUSTED",
                    503 => "UNAVAILABLE",
                    504 => "DEADLINE_EXCEEDED",
                    _ => "INTERNAL",
                },
            },
        }, ct);
    }

    private static string ReadUpstreamMessage(ReadOnlySpan<byte> raw)
    {
        try
        {
            using var body = JsonDocument.Parse(raw.ToArray());
            if (body.RootElement.ValueKind == JsonValueKind.Object
                && body.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String
                && message.GetString() is { Length: > 0 } text)
                return text;
        }
        catch (JsonException) { }
        return "Copilot rejected the Gemini request.";
    }
}

internal sealed class GeminiModelsEndpointTag;
