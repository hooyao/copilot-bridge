using CopilotBridge.Cli.Models.Copilot;

namespace CopilotBridge.Cli.Pipeline.Routing;

internal static class GeminiNeon
{
    public const string ModelId = "gemini-4-neon";
    public const string NativeApiVersion = "v1beta";

    public static bool SupportsNativeGateway(CopilotModel model) =>
        model.Id == ModelId && model.SupportedEndpoints?.Contains("/interactions", StringComparer.Ordinal) == true;
}
