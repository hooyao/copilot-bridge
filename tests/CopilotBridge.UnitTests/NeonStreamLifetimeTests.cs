using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Endpoints.Gemini;
using CopilotBridge.Cli.Hosting.Options;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Strategies.ChatCompletions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CopilotBridge.UnitTests;

public sealed class NeonStreamLifetimeTests
{
    [Fact]
    public async Task Silent_Chat_request_keeps_alive_and_cancels_without_affecting_another_request()
    {
        using var disconnected = new CancellationTokenSource();
        var delayed = new PausedStream("""
            data: {"id":"turn_silent","choices":[{"index":0,"delta":{"role":"assistant"}}]}
            """ + "\n\n");
        var silent = await StrategyAsync(delayed, disconnected.Token);
        await using var events = silent.Response.EventStream!.GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        Assert.Equal("message_start", events.Current.EventType);
        Assert.Contains("turn_silent", events.Current.Data);

        var keepalive = events.MoveNextAsync().AsTask();
        var quick = new MemoryStream(Encoding.UTF8.GetBytes("""
            data: {"id":"turn_quick","choices":[{"index":0,"delta":{"content":"only the quick turn"},"finish_reason":"stop"}]}

            data: [DONE]
            """ + "\n\n"));
        var completed = await StrategyAsync(quick, CancellationToken.None);
        var output = new List<string>();
        await foreach (var item in completed.Response.EventStream!)
            output.Add(item.Data);
        Assert.Contains(output, row => row.Contains("only the quick turn", StringComparison.Ordinal));
        Assert.DoesNotContain(output, row => row.Contains("turn_silent", StringComparison.Ordinal));

        Assert.True(await keepalive.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("ping", events.Current.EventType);
        var pending = events.MoveNextAsync().AsTask();
        await disconnected.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(delayed.Disposed);
    }

    [Fact]
    public async Task Buffered_Chat_tool_deltas_do_not_postpone_downstream_keepalives()
    {
        using var disconnected = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var upstream = new PausedStream("""
            data: {"id":"turn","choices":[{"index":0,"delta":{"role":"assistant"}}]}
            """ + "\n\n", """
            data: {"id":"turn","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":" "}}]}}]}
            """ + "\n\n");
        var context = await StrategyAsync(upstream, disconnected.Token);
        await using var events = context.Response.EventStream!.GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        Assert.Equal("message_start", events.Current.EventType);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal("ping", events.Current.EventType);
        Assert.True(upstream.RepeatedFrames > 0);
        await disconnected.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.MoveNextAsync().AsTask());
    }

    [Theory]
    [InlineData("data: {not JSON\n\n")]
    [InlineData("data: {\"id\":\"turn\",\"choices\":[{\"finish_reason\":\"tool_calls\",\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"function\":{\"name\":\"read\",\"arguments\":\"{\"}}]}}]}\n\ndata: [DONE]\n\n")]
    public async Task Invalid_Chat_frame_after_message_start_raises_the_bounded_stream_error(string invalid)
    {
        using var upstream = new MemoryStream(Encoding.UTF8.GetBytes("""
            data: {"id":"turn","choices":[{"delta":{"role":"assistant"}}]}
            """ + "\n\n" + invalid));
        var context = await StrategyAsync(upstream, CancellationToken.None);
        await using var events = context.Response.EventStream!.GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        Assert.Equal("message_start", events.Current.EventType);
        var failure = await Assert.ThrowsAsync<UpstreamResponseFailedException>(
            () => events.MoveNextAsync().AsTask());
        Assert.Equal("invalid_neon_chat_completion", failure.Code);
    }

    [Fact]
    public async Task Gemini_flushes_completion_even_when_upstream_does_not_close()
    {
        var paused = new PausedStream("""
            data: {"event_type":"interaction.completed","interaction":{"status":"completed","usage":{"total_tokens":4}}}
            """ + "\n\n");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var context = GeminiContext();
        context.RequestAborted = deadline.Token;
        await GeminiModelsEndpoint.ExecuteAsync(context, "gemini-4-neon:streamGenerateContent",
            new FakeClient(paused), null!, Audit(), Timeouts(), NullLogger<GeminiModelsEndpointTag>.Instance);
        Assert.False(paused.Waiting.Task.IsCompleted);
        Assert.True(paused.Disposed);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Contains("\"finishReason\":\"STOP\"",
            Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Theory]
    [InlineData("generateContent", """{"contents":[{"role":"user","parts":[{"text":"Reply OK."}]}],"cachedContent":"cachedContents/context"}""")]
    [InlineData("countTokens", """{"contents":[{"role":"user","parts":[{"text":"Reply OK."}]}],"cachedContent":"cachedContents/context"}""")]
    [InlineData("countTokens", """{"generateContentRequest":{"contents":[{"role":"user","parts":[{"text":"Reply OK."}]}],"cachedContent":"cachedContents/context"}}""")]
    [InlineData("countTokens", """{"generateContentRequest":{"contents":[{"role":"user","parts":[{"text":"Reply OK."}]}]},"cachedContent":"cachedContents/context"}""")]
    public async Task Gemini_rejects_cached_content_in_generation_and_count_requests(string method, string body)
    {
        var context = GeminiContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));

        await GeminiModelsEndpoint.ExecuteAsync(context, $"gemini-4-neon:{method}",
            null!, null!, Audit(), Timeouts(), NullLogger<GeminiModelsEndpointTag>.Instance);

        Assert.Equal(400, context.Response.StatusCode);
        Assert.Contains("\"status\":\"INVALID_ARGUMENT\"",
            Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Fact]
    public async Task Malformed_Interactions_stream_returns_a_Google_error_before_any_candidate()
    {
        var malformed = new MemoryStream("data: {not JSON}\n\n"u8.ToArray());
        var context = GeminiContext();

        await GeminiModelsEndpoint.ExecuteAsync(context, "gemini-4-neon:streamGenerateContent",
            new FakeClient(malformed), null!, Audit(), Timeouts(), NullLogger<GeminiModelsEndpointTag>.Instance);

        Assert.Equal(502, context.Response.StatusCode);
        Assert.Contains("\"status\":\"INTERNAL\"", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Fact]
    public async Task Gemini_disconnect_closes_its_native_upstream_stream()
    {
        var paused = new PausedStream("");
        using var disconnected = new CancellationTokenSource();
        var context = GeminiContext();
        context.RequestAborted = disconnected.Token;
        var request = GeminiModelsEndpoint.ExecuteAsync(context, "gemini-4-neon:streamGenerateContent",
            new FakeClient(paused), null!, Audit(), Timeouts(), NullLogger<GeminiModelsEndpointTag>.Instance);
        await paused.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await disconnected.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.True(paused.Disposed);
    }

    private static async Task<BridgeContext<MessagesRequest>> StrategyAsync(Stream upstream, CancellationToken ct)
    {
        var context = new BridgeContext<MessagesRequest>
        {
            Request = new BridgeRequest<MessagesRequest>
            {
                Path = "/cc/v1/messages", Method = "POST",
                Body = new MessagesRequest
                {
                    Model = "gemini-4-neon", Messages = [], Stream = true, Tools = [new Tool { Name = "read" }],
                },
            },
            Response = new BridgeResponse(),
            Ct = ct,
        };
        await new CopilotChatCompletionsStrategy(new FakeClient(upstream), context, Audit(), Timeouts()).ForwardAsync();
        return context;
    }

    private static DefaultHttpContext GeminiContext()
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?alt=sse");
        context.Request.Body = new MemoryStream(
            """{"contents":[{"role":"user","parts":[{"text":"Reply OK."}]}]}"""u8.ToArray());
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static RequestAudit Audit() =>
        new(Options.Create(new TracingOptions()), NullLogger<MessagesRequest>.Instance);

    private static IOptions<UpstreamTimeoutOptions> Timeouts() =>
        Options.Create(new UpstreamTimeoutOptions { KeepAliveIntervalSeconds = 1, StreamIdleTimeoutSeconds = 10 });

    private sealed class FakeClient(Stream stream) : ICopilotChatClient
    {
        public ValueTask<HttpResponseMessage> PostChatCompletionsAsync(ReadOnlyMemory<byte> body,
            bool vision = false, IReadOnlyDictionary<string, string?>? copilotHeaderOverrides = null,
            CancellationToken ct = default) => Response();

        public ValueTask<HttpResponseMessage> PostInteractionsAsync(ReadOnlyMemory<byte> body,
            bool vision = false, CancellationToken ct = default) => Response();

        private ValueTask<HttpResponseMessage> Response()
        {
            var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class PausedStream(string opening, string? repeated = null) : MemoryStream(Encoding.UTF8.GetBytes(opening))
    {
        private readonly byte[]? _repetition = repeated is null ? null : Encoding.UTF8.GetBytes(repeated);
        private int _offset;
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public int RepeatedFrames { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var size = await base.ReadAsync(buffer, ct);
            if (size != 0) return size;
            Waiting.TrySetResult();
            if (_repetition is null)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return 0;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            var count = Math.Min(buffer.Length, _repetition.Length - _offset);
            _repetition.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            if (_offset == _repetition.Length)
            {
                _offset = 0;
                RepeatedFrames++;
            }
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
