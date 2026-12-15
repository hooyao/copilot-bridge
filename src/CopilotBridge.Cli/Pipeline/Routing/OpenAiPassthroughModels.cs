using System.Text.Json;

namespace CopilotBridge.Cli.Pipeline.Routing;

internal static class OpenAiPassthroughModels
{
    // AccountModelContractTests: exact IDs accepted streaming function tools
    // on 2026-12-15 despite discovery omitting supported_endpoints.
    public static bool IsLegacyChat(string id) => id is
        "gpt-3.5-turbo" or "gpt-3.5-turbo-0613" or "gpt-4" or "gpt-4-0613" or
        "gpt-4-0125-preview" or "gpt-4-o-preview" or "gpt-4.1" or "gpt-4.1-2025-04-14" or "gpt-4o" or
        "gpt-4o-2024-05-13" or "gpt-4o-2024-08-06" or "gpt-4o-2024-11-20" or
        "gpt-4o-mini" or "gpt-4o-mini-2024-07-18";

    public const string Grok = "grok-4.7";

    // Read only the top-level discriminator. Opaque tool items may not be
    // representable by the typed Codex request. Never normalize dated IDs.
    public static bool IsGrokRequest(ReadOnlySpan<byte> body)
    {
        var reader = new Utf8JsonReader(body);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var model = reader.ValueTextEquals("model"u8);
            if (!reader.Read()) return false;
            if (model) return reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(Grok);
            reader.Skip();
        }
        return false;
    }
}
