using System.Net;
using System.Text;
using CopilotBridge.Cli.Endpoints.Codex;
using CopilotBridge.Cli.Hosting.Logging;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Auth;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Hosting.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CopilotBridge.UnitTests;

/// <summary>
/// Pins the idempotent-retry behavior of <see cref="CopilotClient.PostMessagesAsync"/>:
/// transient connection-layer failures that occur BEFORE response headers are
/// read are retried (the body was never processed upstream, so re-send is
/// safe), the retry budget is honored, non-transient failures propagate
/// immediately, and a successful send is returned without retry. Uses a fake
/// <see cref="HttpMessageHandler"/> to script the SendAsync outcomes.
/// </summary>
public class CopilotClientRetryTests
{
    [Fact]
    public async Task Downstream_provider_sentinel_can_never_replace_AuthService_upstream_token()
    {
        const string realToken = "copilot-real-upstream-token-do-not-leak";
        var handler = new AuthorizationCaptureHandler();
        var client = BuildClient(handler, maxRetries: 0, auth: new FixedAuth(realToken));

        _ = await client.GetModelsAsync();
        using var responses = await client.PostResponsesAsync(
            System.Text.Encoding.UTF8.GetBytes("{}"));

        Assert.Equal(["Bearer " + realToken, "Bearer " + realToken], handler.Authorizations);
        Assert.DoesNotContain(handler.Authorizations,
            value => value.Contains(AuthCommand.ProviderSentinel, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(CopilotHeaderFactory.DefaultIntegrationId)]
    [InlineData(CopilotHeaderFactory.CustomOAuthIntegrationId)]
    public async Task Copilot_lease_integration_id_reaches_every_CAPI_request(
        string integrationId)
    {
        var handler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[]}"),
            },
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var client = BuildClient(
            handler, maxRetries: 0, auth: new FixedAuth("lease-token", integrationId));

        _ = await client.GetModelsAsync();
        using var response = await client.PostResponsesAsync(
            System.Text.Encoding.UTF8.GetBytes("{}"));

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
            Assert.Equal(integrationId, request.Headers["Copilot-Integration-Id"]));
    }

    // ── TransientUpstreamError classification ────────────────────────────

    [Fact]
    public void Classifier_HttpRequestException_IsTransient()
    {
        Assert.True(TransientUpstreamError.Is(
            new HttpRequestException("net_http_client_execution_error")));
    }

    [Fact]
    public void Classifier_WrappedSocketException_IsTransient()
    {
        var inner = new System.Net.Sockets.SocketException(10054); // connection reset
        Assert.True(TransientUpstreamError.Is(new HttpRequestException("boom", inner)));
    }

    [Fact]
    public void Classifier_AuthenticationException_IsTransient()
    {
        // net_http_ssl_connection_failed surfaces as AuthenticationException.
        Assert.True(TransientUpstreamError.Is(
            new System.Security.Authentication.AuthenticationException("handshake failed")));
    }

    [Fact]
    public void Classifier_PlainInvalidOperation_IsNotTransient()
    {
        Assert.False(TransientUpstreamError.Is(new InvalidOperationException("bug")));
    }

    // ── PostMessagesAsync retry behavior ─────────────────────────────────

    [Fact]
    public async Task PostMessages_TransientThenSuccess_RetriesAndReturns()
    {
        // Fail twice transiently, then succeed. MaxRetries=2 → 3 total sends.
        var handler = new ScriptedHandler(
        [
            () => throw new HttpRequestException("net_http_client_execution_error"),
            () => throw new HttpRequestException("net_http_client_execution_error"),
            () => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var client = BuildClient(handler, maxRetries: 2);

        using var resp = await client.PostMessagesAsync(SomeBody());

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(3, handler.CallCount);
    }

    [Fact]
    public async Task PostMessages_FirstAttemptSucceeds_NoRetry()
    {
        var handler = new ScriptedHandler(
        [
            () => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var client = BuildClient(handler, maxRetries: 2);

        using var resp = await client.PostMessagesAsync(SomeBody());

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task PostMessages_TransientBeyondBudget_Throws()
    {
        // Always fail transiently; MaxRetries=2 → 3 attempts, then propagate.
        var handler = new ScriptedHandler(Enumerable.Repeat<Func<HttpResponseMessage>>(
            () => throw new HttpRequestException("net_http_client_execution_error"), 10).ToArray());
        var client = BuildClient(handler, maxRetries: 2);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PostMessagesAsync(SomeBody()).AsTask());

        Assert.Equal(3, handler.CallCount);   // 1 initial + 2 retries
    }

    [Fact]
    public async Task PostMessages_NonTransientError_NoRetry()
    {
        var handler = new ScriptedHandler(
        [
            () => throw new InvalidOperationException("genuine bug"),
            () => new HttpResponseMessage(HttpStatusCode.OK),   // never reached
        ]);
        var client = BuildClient(handler, maxRetries: 2);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.PostMessagesAsync(SomeBody()).AsTask());

        Assert.Equal(1, handler.CallCount);   // not retried
    }

    [Fact]
    public async Task PostMessages_RetriesDisabled_ThrowsOnFirstTransient()
    {
        var handler = new ScriptedHandler(
        [
            () => throw new HttpRequestException("net_http_client_execution_error"),
            () => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var client = BuildClient(handler, maxRetries: 0);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PostMessagesAsync(SomeBody()).AsTask());

        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task PostMessages_HttpErrorStatus_NotRetried()
    {
        // A 502 RESPONSE (not an exception) means headers were received — the
        // request reached upstream, so it is NOT retried. The client returns
        // the response as-is and the endpoint maps it.
        var handler = new ScriptedHandler(
        [
            () => new HttpResponseMessage(HttpStatusCode.BadGateway),
            () => new HttpResponseMessage(HttpStatusCode.OK),   // never reached
        ]);
        var client = BuildClient(handler, maxRetries: 2);

        using var resp = await client.PostMessagesAsync(SomeBody());

        Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
        Assert.Equal(1, handler.CallCount);
    }

    // ── Authentication rejection replay contract ───────────────────────

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task PostResponses_FirstAuthRejection_RefreshesLeaseAndReplaysExactBytesOnce(
        HttpStatusCode rejectionStatus)
    {
        var rejectedContent = new DisposalTrackingContent();
        var handler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(rejectionStatus) { Content = rejectedContent },
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var auth = new RotatingAuth();
        var client = BuildClient(handler, maxRetries: 0, auth: auth);
        var body = System.Text.Encoding.UTF8.GetBytes("{\"model\":\"gpt-5.6-sol\",\"stream\":true}");

        using var response = await client.PostResponsesAsync(body, vision: true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(1, auth.RejectionCount);
        Assert.Equal([ReasonFor(rejectionStatus)], auth.RejectionReasons);
        var requests = handler.Requests.ToArray();
        Assert.Equal("Bearer old-copilot-token", requests[0].Authorization);
        Assert.Equal("Bearer new-copilot-token", requests[1].Authorization);
        Assert.Equal("https://api.old.test/responses", requests[0].Uri.AbsoluteUri);
        Assert.Equal("https://api.new.test/responses", requests[1].Uri.AbsoluteUri);
        Assert.Equal(body, requests[0].Body);
        Assert.Equal(body, requests[1].Body);
        Assert.Equal("true", requests[0].Headers["Copilot-Vision-Request"]);
        Assert.Equal("true", requests[1].Headers["Copilot-Vision-Request"]);
        Assert.True(rejectedContent.Disposed);
    }

    [Theory]
    [InlineData("/chat/completions")]
    [InlineData("/interactions")]
    public async Task Neon_generation_replays_the_original_body_at_the_same_path_with_the_refreshed_lease(
        string endpoint)
    {
        var rejectedContent = new DisposalTrackingContent();
        var handler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = rejectedContent },
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var auth = new RotatingAuth();
        ICopilotChatClient client = BuildClient(handler, maxRetries: 0, auth: auth);
        var body = "{ \"model\": \"gemini-4-neon\", \"stream\": true }"u8.ToArray();

        using var response = endpoint == "/interactions"
            ? await client.PostInteractionsAsync(body)
            : await client.PostChatCompletionsAsync(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, auth.RejectionCount);
        Assert.Collection(handler.Requests,
            first =>
            {
                Assert.Equal("https://api.old.test" + endpoint, first.Uri.AbsoluteUri);
                Assert.Equal("Bearer old-copilot-token", first.Authorization);
                Assert.Equal(body, first.Body);
            },
            replay =>
            {
                Assert.Equal("https://api.new.test" + endpoint, replay.Uri.AbsoluteUri);
                Assert.Equal("Bearer new-copilot-token", replay.Authorization);
                Assert.Equal(body, replay.Body);
            });
        Assert.True(rejectedContent.Disposed);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task PostMessages_FirstAuthRejection_PreservesBetaOverridesAndBodyOnReplay(
        HttpStatusCode rejectionStatus)
    {
        var handler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(rejectionStatus),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var client = BuildClient(handler, maxRetries: 0, auth: new RotatingAuth());
        var body = System.Text.Encoding.UTF8.GetBytes("{\"model\":\"claude-opus-5\",\"stream\":true}");
        var overrides = new Dictionary<string, string?>
        {
            ["Editor-Version"] = "vscode/contract-test",
        };

        using var response = await client.PostMessagesAsync(
            body,
            vision: true,
            anthropicBeta: ["beta-one", "beta-two"],
            copilotHeaderOverrides: overrides);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var requests = handler.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.All(requests, request =>
        {
            Assert.Equal(body, request.Body);
            Assert.Equal("beta-one,beta-two", request.Headers["anthropic-beta"]);
            Assert.Equal("vscode/contract-test", request.Headers["Editor-Version"]);
            Assert.Equal("true", request.Headers["Copilot-Vision-Request"]);
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ModelsAndCountTokens_FirstAuthRejection_EachRefreshAndReplayOnce(
        HttpStatusCode rejectionStatus)
    {
        var modelHandler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(rejectionStatus),
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[]}"),
            },
        ]);
        var modelClient = BuildClient(modelHandler, maxRetries: 0, auth: new RotatingAuth());

        var models = await modelClient.GetModelsAsync();

        Assert.Empty(models.Data);
        Assert.Equal(2, modelHandler.Requests.Count);

        var countHandler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(rejectionStatus),
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"input_tokens\":7}"),
            },
        ]);
        var countClient = BuildClient(countHandler, maxRetries: 0, auth: new RotatingAuth());
        var body = System.Text.Encoding.UTF8.GetBytes("{\"model\":\"claude-opus-5\"}");

        using var countResponse = await countClient.PostCountTokensAsync(body);

        Assert.Equal(HttpStatusCode.OK, countResponse.StatusCode);
        Assert.Equal(2, countHandler.Requests.Count);
        Assert.All(countHandler.Requests, request => Assert.Equal(body, request.Body));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    public async Task SecondAuthRejection_IsTerminalAndNeverLoops(
        HttpStatusCode firstStatus,
        HttpStatusCode secondStatus)
    {
        var handler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(firstStatus),
            _ => new HttpResponseMessage(secondStatus),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var auth = new RotatingAuth();
        var client = BuildClient(handler, maxRetries: 0, auth: auth);

        using var response = await client.PostResponsesAsync(SomeBody());

        Assert.Equal(secondStatus, response.StatusCode);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(1, auth.RejectionCount);
        Assert.Equal([ReasonFor(firstStatus)], auth.RejectionReasons);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RejectedGeneration_ReusesAlreadyPublishedNewerLeaseWithoutExchange(
        HttpStatusCode rejectionStatus)
    {
        var auth = new RacingAuth();
        var handler = new CapturingScriptedHandler([
            _ =>
            {
                auth.PublishNewerLease();
                return new HttpResponseMessage(rejectionStatus);
            },
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var client = BuildClient(handler, maxRetries: 0, auth: auth);

        using var response = await client.PostResponsesAsync(SomeBody());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(1, auth.RejectionCount);
        Assert.Equal(0, auth.ExchangeAfterRejectionCount);
        Assert.Equal("Bearer generation-one-token", handler.Requests.ElementAt(0).Authorization);
        Assert.Equal("Bearer generation-two-token", handler.Requests.ElementAt(1).Authorization);
    }

    [Fact]
    public async Task First403_LogsRecoveryWithoutPrematurePolicyClassification()
    {
        var logger = new CaptureLogger();
        var handler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var client = BuildClient(
            handler, maxRetries: 0, auth: new RotatingAuth(), logger: logger);

        using var response = await client.PostResponsesAsync(SomeBody());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(logger.Messages, message =>
            message.Contains("status=403 generation=1", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message =>
            message.Contains("authentication replay outcome=success", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains("classification=policy_or_entitlement", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains("old-copilot-token", StringComparison.Ordinal)
            || message.Contains("new-copilot-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Terminal_direct_401_does_not_claim_refresh_or_replay()
    {
        var logger = new CaptureLogger();
        var handler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized),
        ]);
        var client = BuildClient(
            handler, maxRetries: 0, auth: new TerminalDirectAuth(), logger: logger);

        await Assert.ThrowsAsync<GitHubReauthenticationRequiredException>(() =>
            client.PostResponsesAsync(SomeBody()).AsTask());

        Assert.Single(handler.Requests);
        Assert.Contains(logger.Messages, message =>
            message.Contains("status=401 generation=1", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains("refreshing", StringComparison.OrdinalIgnoreCase)
            || message.Contains("replaying once", StringComparison.OrdinalIgnoreCase)
            || message.Contains("authentication replay outcome", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replayed403_LogsTerminalPolicyClassificationAfterAuthReplay()
    {
        var logger = new CaptureLogger();
        var handler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => new HttpResponseMessage(HttpStatusCode.Forbidden),
        ]);
        var client = BuildClient(
            handler, maxRetries: 0, auth: new RotatingAuth(), logger: logger);

        using var response = await client.PostResponsesAsync(SomeBody());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(logger.Messages, message =>
            message.Contains(
                "classification=policy_or_entitlement_after_auth_replay",
                StringComparison.Ordinal));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.PaymentRequired)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task NonAuthRejectionStatus_NeverTriggersAuthReplay(HttpStatusCode status)
    {
        var handler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(status),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var auth = new RotatingAuth();
        var client = BuildClient(handler, maxRetries: 0, auth: auth);

        using var response = await client.PostResponsesAsync(SomeBody());

        Assert.Equal(status, response.StatusCode);
        Assert.Single(handler.Requests);
        Assert.Equal(0, auth.RejectionCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task AuthReplay_DoesNotResetConsumedTransientRetryBudget(
        HttpStatusCode rejectionStatus)
    {
        var handler = new ScriptedHandler([
            () => throw new HttpRequestException("first connection failure"),
            () => new HttpResponseMessage(rejectionStatus),
            () => throw new HttpRequestException("second connection failure"),
            () => new HttpResponseMessage(HttpStatusCode.OK),
        ]);
        var auth = new RotatingAuth();
        var client = BuildClient(handler, maxRetries: 1, auth: auth);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PostResponsesAsync(SomeBody()).AsTask());

        Assert.Equal(3, handler.CallCount);
        Assert.Equal(1, auth.RejectionCount);
    }

    [Fact]
    public async Task AuthReplay_StillAppliesOneFullFirstByteBudgetToReplay()
    {
        var handler = new First401ThenStallHandler();
        var auth = new RotatingAuth();
        var client = BuildClient(
            handler,
            maxRetries: 3,
            timeout: new UpstreamTimeoutOptions
            {
                FirstByteTimeoutSeconds = 1,
                StreamIdleTimeoutSeconds = 0,
            },
            auth: auth);

        await Assert.ThrowsAsync<UpstreamTimeoutException>(() =>
            client.PostResponsesAsync(SomeBody()).AsTask());

        Assert.Equal(2, handler.CallCount);
        Assert.Equal(1, auth.RejectionCount);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private static ReadOnlyMemory<byte> SomeBody() =>
        System.Text.Encoding.UTF8.GetBytes("""{"model":"claude-opus-4.8","messages":[]}""");

    private static CopilotLeaseRejectionReason ReasonFor(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => CopilotLeaseRejectionReason.Unauthorized,
        HttpStatusCode.Forbidden => CopilotLeaseRejectionReason.Forbidden,
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    [Theory]
    [InlineData("/openai/chat/completions", """{"messages":[{"content":[{"type":"image\u005furl","image\u005furl":{"url":"image"}}]}]}""", true)]
    [InlineData("/codex/chat/completions", """{"messages":[{"content":"image_url"}]}""", false)]
    [InlineData("/openai/embeddings", """{"input":["image_url"]}""", false)]
    public async Task Passthrough_detects_image_blocks_and_audits_interrupted_transfers(
        string path, string request, bool vision)
    {
        var prefix = "partial data"u8.ToArray();
        var handler = new CapturingScriptedHandler([
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ResponsesStreamFaultEndpointContractTests.FaultAfterPrefixStream(
                    prefix, new IOException("disconnected"))),
            },
        ]);
        var recorder = new RecordingLoggerProvider();
        using var logger = LoggerFactory.Create(builder => builder.AddProvider(recorder));
        var audit = TestAudit.Create(true, logger.CreateLogger<MessagesRequest>());
        var http = ResponsesStreamFaultEndpointContractTests.BuildHttpContext(path, request, out var response);

        await OpenAiPassthrough.HandleAsync(http, BuildClient(handler, 0), audit,
            Options.Create(new UpstreamTimeoutOptions()), NullLogger<CopilotClient>.Instance);

        var posted = Assert.Single(handler.Requests);
        Assert.Equal(Encoding.UTF8.GetBytes(request), posted.Body);
        Assert.Equal(vision, posted.Headers.ContainsKey("Copilot-Vision-Request"));
        Assert.Equal(prefix, response.ToArray());
        var records = recorder.Events.Select(e => e.Properties.GetValueOrDefault("Payload")).OfType<BridgeIoPayload>();
        foreach (var kind in new[] { "upstream-resp", "inbound-resp" })
        {
            var entry = Assert.Single(records, item => item.Kind == kind);
            Assert.Equal(200, entry.Status);
            Assert.Equal(prefix, entry.Body[..entry.BodyLength]);
            Assert.Contains("disconnected", entry.Error);
        }
    }

    private static CopilotClient BuildClient(
        HttpMessageHandler handler,
        int maxRetries,
        UpstreamTimeoutOptions? timeout = null,
        IAuthService? auth = null,
        ILogger<CopilotClient>? logger = null)
    {
        var http = new HttpClient(handler);
        var opts = Options.Create(new UpstreamRetryOptions
        {
            MaxRetries = maxRetries,
            BaseDelayMs = 1,            // keep tests fast
            BackoffMultiplier = 1.0,
            MaxDelayMs = 2,
        });
        // Default: disable the first-byte budget so the existing retry-contract
        // tests exercise only the retry loop, unperturbed by the timeout timer.
        var timeoutOpts = Options.Create(timeout ?? new UpstreamTimeoutOptions
        {
            FirstByteTimeoutSeconds = 0,
            StreamIdleTimeoutSeconds = 0,
        });
        return new CopilotClient(
            new SingleClientHttpClientFactory(http), auth ?? new FakeAuth(), new CopilotHeaderFactory(), opts, timeoutOpts,
            logger ?? NullLogger<CopilotClient>.Instance);
    }

    /// <summary>HttpMessageHandler that returns/throws per a scripted list, one per call.</summary>
    private sealed class ScriptedHandler(Func<HttpResponseMessage>[] script) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var idx = CallCount;
            CallCount++;
            var action = idx < script.Length ? script[idx] : script[^1];
            try
            {
                return Task.FromResult(action());
            }
            catch (Exception ex)
            {
                return Task.FromException<HttpResponseMessage>(ex);
            }
        }
    }

    private sealed class CapturingScriptedHandler(
        Func<HttpRequestMessage, HttpResponseMessage>[] script) : HttpMessageHandler
    {
        private int _callCount;
        public System.Collections.Concurrent.ConcurrentQueue<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? Array.Empty<byte>()
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
                headers[header.Key] = string.Join(',', header.Value);
            Requests.Enqueue(new CapturedRequest(
                request.RequestUri!,
                request.Headers.Authorization?.ToString() ?? "",
                body,
                headers));
            var index = Interlocked.Increment(ref _callCount) - 1;
            return script[Math.Min(index, script.Length - 1)](request);
        }
    }

    private sealed record CapturedRequest(
        Uri Uri,
        string Authorization,
        byte[] Body,
        Dictionary<string, string> Headers);

    private sealed class DisposalTrackingContent : StringContent
    {
        public DisposalTrackingContent() : base("unauthorized") { }
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class First401ThenStallHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            if (CallCount == 1)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    /// <summary>Minimal IAuthService that returns a fixed token + base URL without network.</summary>
    private sealed class FakeAuth : IAuthService
    {
        public bool IsAuthenticated => true;
        public string TokenLocation => "(test)";
        public string? CopilotApiBaseUrl => "https://api.test.githubcopilot.com";
        public DateTimeOffset? CopilotTokenExpiry => DateTimeOffset.MaxValue;
        public ValueTask<string> EnsureGitHubTokenAsync(CancellationToken ct = default) =>
            ValueTask.FromResult("gh-token");
        public ValueTask<CopilotAuthLease> GetCopilotTokenAsync(
            CopilotLeaseRejection? rejection = null, CancellationToken ct = default) =>
            ValueTask.FromResult(new CopilotAuthLease
            {
                Token = "test-token", ApiBaseUrl = CopilotApiBaseUrl!,
                RefreshAt = DateTimeOffset.MaxValue, ServerExpiresAt = DateTimeOffset.MaxValue, Generation = 1,
            });
        public void SignOut() { }
    }

    private sealed class FixedAuth(
        string token,
        string integrationId = CopilotHeaderFactory.DefaultIntegrationId) : IAuthService
    {
        public bool IsAuthenticated => true;
        public string TokenLocation => "(test)";
        public string? CopilotApiBaseUrl => "https://api.test.githubcopilot.com";
        public DateTimeOffset? CopilotTokenExpiry => DateTimeOffset.MaxValue;
        public ValueTask<string> EnsureGitHubTokenAsync(CancellationToken ct = default) => ValueTask.FromResult(token);
        public ValueTask<CopilotAuthLease> GetCopilotTokenAsync(
            CopilotLeaseRejection? rejection = null, CancellationToken ct = default) =>
            ValueTask.FromResult(new CopilotAuthLease
            {
                Token = token, ApiBaseUrl = CopilotApiBaseUrl!,
                RefreshAt = DateTimeOffset.MaxValue, ServerExpiresAt = DateTimeOffset.MaxValue,
                Generation = 1, IntegrationId = integrationId,
            });
        public void SignOut() { }
    }

    private sealed class RotatingAuth : IAuthService
    {
        private CopilotAuthLease _current = Lease(
            "old-copilot-token", "https://api.old.test", generation: 1);

        public int RejectionCount { get; private set; }
        public List<CopilotLeaseRejectionReason> RejectionReasons { get; } = [];
        public bool IsAuthenticated => true;
        public string TokenLocation => "(test)";
        public string? CopilotApiBaseUrl => _current.ApiBaseUrl;
        public DateTimeOffset? CopilotTokenExpiry => _current.ServerExpiresAt;
        public ValueTask<string> EnsureGitHubTokenAsync(CancellationToken ct = default) =>
            ValueTask.FromResult("gh-token");

        public ValueTask<CopilotAuthLease> GetCopilotTokenAsync(
            CopilotLeaseRejection? rejection = null,
            CancellationToken ct = default)
        {
            if (rejection?.Lease.Generation == _current.Generation)
            {
                RejectionCount++;
                RejectionReasons.Add(rejection.Value.Reason);
                _current = Lease("new-copilot-token", "https://api.new.test", generation: 2);
            }
            return ValueTask.FromResult(_current);
        }

        public void SignOut() { }

        private static CopilotAuthLease Lease(string token, string baseUrl, long generation) => new()
        {
            Token = token,
            ApiBaseUrl = baseUrl,
            RefreshAt = DateTimeOffset.MaxValue,
            ServerExpiresAt = DateTimeOffset.MaxValue,
            Generation = generation,
        };
    }

    private sealed class TerminalDirectAuth : IAuthService
    {
        private readonly CopilotAuthLease _lease = new()
        {
            Token = "terminal-direct-token",
            ApiBaseUrl = "https://api.githubcopilot.com",
            RefreshAt = DateTimeOffset.MaxValue,
            ServerExpiresAt = DateTimeOffset.MaxValue,
            Generation = 1,
            Kind = CopilotLeaseKind.Direct,
            CredentialVersion = 2,
            CredentialId = "terminal-direct-id",
            CredentialGeneration = 1,
        };

        public bool IsAuthenticated => true;
        public string TokenLocation => "(test)";
        public string? CopilotApiBaseUrl => _lease.ApiBaseUrl;
        public DateTimeOffset? CopilotTokenExpiry => _lease.ServerExpiresAt;
        public ValueTask<string> EnsureGitHubTokenAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(_lease.Token);

        public ValueTask<CopilotAuthLease> GetCopilotTokenAsync(
            CopilotLeaseRejection? rejection = null,
            CancellationToken ct = default)
        {
            if (rejection is not null)
                throw new GitHubReauthenticationRequiredException("direct credential rejected");
            return ValueTask.FromResult(_lease);
        }

        public void SignOut() { }
    }

    private sealed class RacingAuth : IAuthService
    {
        private CopilotAuthLease _current = Lease(
            "generation-one-token", "https://api.generation-one.test", 1);

        public int RejectionCount { get; private set; }
        public int ExchangeAfterRejectionCount { get; private set; }
        public bool IsAuthenticated => true;
        public string TokenLocation => "(test)";
        public string? CopilotApiBaseUrl => _current.ApiBaseUrl;
        public DateTimeOffset? CopilotTokenExpiry => _current.ServerExpiresAt;
        public ValueTask<string> EnsureGitHubTokenAsync(CancellationToken ct = default) =>
            ValueTask.FromResult("gh-token");

        public void PublishNewerLease() =>
            _current = Lease(
                "generation-two-token", "https://api.generation-two.test", 2);

        public ValueTask<CopilotAuthLease> GetCopilotTokenAsync(
            CopilotLeaseRejection? rejection = null,
            CancellationToken ct = default)
        {
            if (rejection is not null)
            {
                RejectionCount++;
                if (rejection.Value.Lease.Generation == _current.Generation)
                {
                    ExchangeAfterRejectionCount++;
                    _current = Lease(
                        "generation-three-token", "https://api.generation-three.test", 3);
                }
            }
            return ValueTask.FromResult(_current);
        }

        public void SignOut() { }

        private static CopilotAuthLease Lease(
            string token, string baseUrl, long generation) => new()
        {
            Token = token,
            ApiBaseUrl = baseUrl,
            RefreshAt = DateTimeOffset.MaxValue,
            ServerExpiresAt = DateTimeOffset.MaxValue,
            Generation = generation,
        };
    }

    private sealed class CaptureLogger : ILogger<CopilotClient>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private sealed class AuthorizationCaptureHandler : HttpMessageHandler
    {
        public List<string> Authorizations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorizations.Add(request.Headers.Authorization?.ToString() ?? "");
            var body = request.Method == HttpMethod.Get
                ? "{\"data\":[]}"
                : "{\"id\":\"resp\",\"object\":\"response\",\"status\":\"completed\",\"output\":[]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body),
            });
        }
    }
}
