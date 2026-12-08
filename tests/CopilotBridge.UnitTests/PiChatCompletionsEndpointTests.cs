using System.Net;
using System.Text;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Endpoints.Pi;
using CopilotBridge.Cli.Hosting.Options;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Pipeline;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CopilotBridge.UnitTests;

public sealed class PiChatCompletionsEndpointTests
{
    private const string NeonRequest =
        """{ "model": "gemini-4-neon", "messages": [{"role":"assistant","reasoning_opaque":"provider-state"}], "stream": true }""";

    [Theory]
    [InlineData(200, "text/event-stream", "data: {\"choices\":[]}\n\ndata: [DONE]\n\n")]
    [InlineData(429, "application/json", """{"error":{"type":"rate_limit","message":"Retry later"}}""")]
    public async Task Exact_neon_request_and_upstream_response_are_forwarded_verbatim(
        int status, string contentType, string responseBody)
    {
        var context = CreateContext(NeonRequest);
        using var content = new StringContent(responseBody, Encoding.UTF8, contentType);
        var client = new StubClient(new HttpResponseMessage((HttpStatusCode)status) { Content = content });

        await CallAsync(context, client);

        Assert.Equal(NeonRequest, Encoding.UTF8.GetString(client.RequestBody!));
        Assert.Equal(status, context.Response.StatusCode);
        Assert.StartsWith(contentType, context.Response.ContentType);
        Assert.Equal(responseBody, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Theory]
    [InlineData("""{"model":"gemini-4-neon-preview","messages":[]}""")]
    [InlineData("""{"model":"gemini-4-neon","messages":{}}""")]
    [InlineData("""[{"model":"gemini-4-neon","messages":[]}]""")]
    [InlineData("{")]
    public async Task Unsupported_or_malformed_neon_request_does_not_reach_upstream(string payload)
    {
        var context = CreateContext(payload);
        var client = new StubClient(null);

        await CallAsync(context, client);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Null(client.RequestBody);
    }

    [Fact]
    public async Task Client_disconnect_cancels_the_read_and_disposes_upstream_content()
    {
        using var disconnected = new CancellationTokenSource();
        var context = CreateContext(NeonRequest);
        context.RequestAborted = disconnected.Token;
        var content = new BlockingContent();
        var client = new StubClient(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

        var request = CallAsync(context, client);
        await content.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await disconnected.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.True(content.Disposed);
    }

    private static DefaultHttpContext CreateContext(string payload)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static Task CallAsync(HttpContext context, ICopilotChatClient client) =>
        PiChatCompletionsEndpoint.HandleAsync(context, client,
            new RequestAudit(Options.Create(new TracingOptions()), NullLogger<MessagesRequest>.Instance),
            Options.Create(new UpstreamTimeoutOptions { StreamIdleTimeoutSeconds = 0 }),
            NullLogger<PiChatCompletionsEndpointTag>.Instance);

    private sealed class StubClient(HttpResponseMessage? response) : ICopilotChatClient
    {
        public byte[]? RequestBody { get; private set; }

        public ValueTask<HttpResponseMessage> PostChatCompletionsAsync(
            ReadOnlyMemory<byte> body, bool vision = false,
            IReadOnlyDictionary<string, string?>? copilotHeaderOverrides = null, CancellationToken ct = default)
        {
            RequestBody = body.ToArray();
            return ValueTask.FromResult(response ?? throw new InvalidOperationException("Unexpected upstream send."));
        }

        public ValueTask<HttpResponseMessage> PostInteractionsAsync(
            ReadOnlyMemory<byte> body, bool vision = false, CancellationToken ct = default) =>
            throw new InvalidOperationException("Unexpected Interactions request.");
    }

    private sealed class BlockingContent : HttpContent
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The blocked read should be cancelled.");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("The endpoint must consume the response incrementally.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
