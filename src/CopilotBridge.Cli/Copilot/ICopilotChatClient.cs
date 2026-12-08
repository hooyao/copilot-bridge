namespace CopilotBridge.Cli.Copilot;

/// <summary>Authenticated generation transport for Copilot's Chat Completions and Interactions APIs.</summary>
internal interface ICopilotChatClient
{
    /// <summary>Posts Chat Completions JSON and transfers ownership of the response to the caller.</summary>
    ValueTask<HttpResponseMessage> PostChatCompletionsAsync(
        ReadOnlyMemory<byte> body,
        bool vision = false,
        IReadOnlyDictionary<string, string?>? copilotHeaderOverrides = null,
        CancellationToken ct = default);

    /// <summary>Posts Interactions JSON and transfers ownership of the response to the caller.</summary>
    ValueTask<HttpResponseMessage> PostInteractionsAsync(
        ReadOnlyMemory<byte> body,
        bool vision = false,
        CancellationToken ct = default);
}
