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
                Body = new MessagesRequest { Model = "gemini-4-neon", Messages = [], Stream = true },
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

    private sealed class PausedStream(string opening) : MemoryStream(Encoding.UTF8.GetBytes(opening))
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var size = await base.ReadAsync(buffer, ct);
            if (size != 0) return size;
            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
