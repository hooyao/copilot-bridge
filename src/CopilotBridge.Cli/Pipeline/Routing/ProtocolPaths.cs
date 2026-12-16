namespace CopilotBridge.Cli.Pipeline.Routing;

internal static class ProtocolPaths
{
    public const string PiModels = "/pi/models";
    public const string Claude = "/claude";
    public const string LegacyClaude = "/cc";
    public const string OpenAi = "/openai";
    public const string LegacyOpenAi = "/codex";

    public const string Messages = "/v1/messages";
    public const string CountTokens = Messages + "/count_tokens";
    public const string AnthropicModels = "/v1/models";
    public const string Responses = "/responses";
    public const string OpenAiModels = "/models";
    public const string Images = "/images";

    public static bool IsAnthropic(string path) =>
        path.StartsWith(Claude + "/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(LegacyClaude + "/", StringComparison.OrdinalIgnoreCase);

    public static bool IsResponses(string path)
    {
        var route = path.AsSpan().TrimEnd('/');
        return route.Equals(OpenAi + Responses, StringComparison.OrdinalIgnoreCase)
            || route.Equals(LegacyOpenAi + Responses, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsClaudeBaseUrl(string? url) => HasPath(url, Claude, LegacyClaude);
    public static bool IsOpenAiBaseUrl(string? url) => HasPath(url, OpenAi, LegacyOpenAi);

    private static bool HasPath(string? url, string primary, string alias)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var path = uri.AbsolutePath.TrimEnd('/');
        return path.EndsWith(primary, StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(alias, StringComparison.OrdinalIgnoreCase);
    }
}
