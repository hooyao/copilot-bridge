using CopilotBridge.Cli.Models.Copilot;

namespace CopilotBridge.Cli.Pipeline.Routing;

internal static class GeminiModels
{
    public const string Neon = "gemini-4-neon";
    public const string Hydrogen = "gemini-4-hydrogen";
    public const string Carbon = "gemini-4-carbon";
    // AccountModelContractTests.Carbon_Interactions_enforces_64000_output_tokens
    // verified the boundary on both minimal and captured Antigravity requests.
    public const int CarbonMaxOutputTokens = 64_000;
    public const string NativeApiVersion = "v1beta";

    // AccountModelContractTests.Gemini_xhigh_contract_is_model_specific. Carbon rejects xhigh.
    public static bool IsKnown(string id) => id is Neon or Hydrogen or Carbon;

    public static bool IsChatTarget([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] RouteTarget? target) =>
        target is { Vendor: BackendVendor.CopilotOpenAi } && IsKnown(target.ModelId);

    public static bool SupportsNativeGateway(CopilotModel model) =>
        IsKnown(model.Id) && !string.Equals(model.Policy?.State, "disabled", StringComparison.OrdinalIgnoreCase)
        && model.SupportedEndpoints?.Contains("/interactions", StringComparer.Ordinal) == true;
}
