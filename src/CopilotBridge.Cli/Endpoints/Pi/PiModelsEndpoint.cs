using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Catalogs;
using CopilotBridge.Cli.Hosting.ClientConfig;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Copilot;
using CopilotBridge.Cli.Pipeline;
using CopilotBridge.Cli.Pipeline.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace CopilotBridge.Cli.Endpoints.Pi;

internal static class PiModelsEndpoint
{
    private static readonly string[] ThinkingLevels = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];

    public static void MapPiModels(this IEndpointRouteBuilder app) =>
        app.MapGet(ProtocolPaths.PiModels, HandleAsync);

    internal static async Task HandleAsync(HttpContext context, CopilotModelCatalogCache cache)
    {
        var ct = context.RequestAborted;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.ContentType = "application/json";
        var catalog = await cache.GetAsync(ct, serveStaleWhileRefreshing: true);
        if (!catalog.IsValidated)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            var error = new JsonObject { ["error"] = "Copilot model discovery is unavailable." };
            await JsonSerializer.SerializeAsync(response.Body, error, JsonContext.Default.JsonObject, ct);
            return;
        }
        // Projection failures should reach the host's normal exception logging.
        // Use the listener port, never the request's Host header.
        var connection = new BridgeConnection(context.Connection.LocalPort);
        var result = new JsonObject { ["models"] = BuildModels(connection, catalog.Models) };
        await JsonSerializer.SerializeAsync(response.Body, result, JsonContext.Default.JsonObject, ct);
    }

    internal static JsonArray BuildModels(BridgeConnection connection, IReadOnlyList<CopilotModel> discovered)
    {
        var registry = new CopilotModelRegistry();
        var responses = new CodexModelProfileCatalog();
        var messages = new ModelProfileCatalog();
        var models = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Prefer Interactions even when discovery splits an ID across multiple rows.
        foreach (var model in discovered.OrderBy(model => model.Id, StringComparer.Ordinal)
                     .ThenByDescending(GeminiModels.SupportsNativeGateway))
        {
            var limits = model.Capabilities?.Limits;
            var supports = model.Capabilities?.Supports;
            if (!model.ModelPickerEnabled || limits?.MaxContextWindowTokens is not > 0 || limits.MaxOutputTokens is not > 0
                || model.Capabilities?.Type is not (null or "chat")
                || supports?.Streaming == false || supports?.ToolCalls == false
                || string.Equals(model.Policy?.State, "disabled", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(model.Id))
                continue;

            var endpoints = model.SupportedEndpoints ?? [];
            var target = registry.Resolve(model.Id);
            string api;
            string url;
            IReadOnlyList<string> efforts;
            JsonObject compat;
            var nativeGemini = GeminiModels.SupportsNativeGateway(model);
            var geminiChat = GeminiModels.IsKnown(model.Id)
                && endpoints.Contains("/chat/completions", StringComparer.Ordinal);
            if (nativeGemini || geminiChat)
            {
                // Copilot can expose the same ID with different endpoints per account.
                api = nativeGemini ? "google-generative-ai" : "openai-completions";
                url = nativeGemini
                    ? connection.GeminiBaseUrl + "/" + GeminiModels.NativeApiVersion
                    : connection.CodexBaseUrl;
                // AccountModelContractTests.Gemini_xhigh_contract_is_model_specific
                efforts = model.Id is GeminiModels.Neon or GeminiModels.Hydrogen
                    ? ["low", "medium", "high", "xhigh"]
                    : ["low", "medium", "high"];
                compat = nativeGemini ? new JsonObject { ["supportsStrictMode"] = false } : ChatCompat(reasoning: true);
            }
            else if (OpenAiPassthroughModels.IsLegacyChat(model.Id)
                && (endpoints.Count == 0 || endpoints.Contains("/chat/completions", StringComparer.Ordinal)))
            {
                api = "openai-completions";
                url = connection.CodexBaseUrl;
                efforts = [];
                compat = ChatCompat(reasoning: false);
            }
            else if (model.Id == OpenAiPassthroughModels.Grok && endpoints.Contains("/responses", StringComparer.Ordinal))
            {
                api = "openai-responses";
                url = connection.CodexBaseUrl;
                // December 2026: Grok 4.7 now accepts max, including a
                // captured Pi tool request (AccountModelContractTests).
                efforts = ["minimal", "low", "medium", "high", "xhigh", "max"];
                compat = new JsonObject { ["supportsStrictMode"] = false, ["supportsLongCacheRetention"] = false };
            }
            else if (target?.Vendor == BackendVendor.CopilotResponses
                && endpoints.Contains("/responses", StringComparer.Ordinal)
                && responses.Get(target.ModelId) is { } responseProfile)
            {
                api = "openai-responses";
                url = connection.CodexBaseUrl;
                efforts = responseProfile.AcceptedEfforts;
                compat = new JsonObject { ["supportsStrictMode"] = false, ["supportsLongCacheRetention"] = false };
            }
            else if (target?.Vendor == BackendVendor.CopilotAnthropic
                && endpoints.Contains("/v1/messages", StringComparer.Ordinal)
                && (messages.Get(target.ModelId) is not null || messages.GetNearest(target.ModelId, out _, out _) is not null))
            {
                var messageProfile = messages.Get(target.ModelId);
                api = "anthropic-messages";
                url = connection.ClaudeCodeBaseUrl;
                efforts = messageProfile?.AcceptedEfforts ?? supports?.ReasoningEffort ?? [];
                compat = new JsonObject
                {
                    ["supportsLongCacheRetention"] = false,
                };
                if (messageProfile?.Thinking == ThinkingPolicy.AdaptiveOnly || supports?.AdaptiveThinking == true)
                    compat["forceAdaptiveThinking"] = true;
            }
            else
            {
                continue;
            }

            if (!seen.Add(model.Id)) continue;
            var input = new JsonArray("text");
            if (!nativeGemini && supports?.Vision == true) input.Add((JsonNode?)JsonValue.Create("image"));
            var reasoning = efforts.Any(effort => effort is not ("none" or "off"));
            var entry = new JsonObject
            {
                ["id"] = model.Id,
                ["name"] = model.Name ?? model.Id,
                ["api"] = api,
                ["baseUrl"] = url,
                ["reasoning"] = reasoning,
                ["input"] = input,
                // Pi requires cost metadata. Copilot does not publish per-token dollar rates.
                ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0 },
                ["contextWindow"] = limits.MaxContextWindowTokens.Value,
                ["maxTokens"] = limits.MaxOutputTokens.Value,
                ["compat"] = compat,
            };
            if (reasoning)
            {
                var map = new JsonObject();
                foreach (var level in ThinkingLevels)
                    map[level] = efforts.Contains(level, StringComparer.Ordinal) ? JsonValue.Create(level) : null;
                if (api == "openai-responses") map["off"] = efforts.Contains("none", StringComparer.Ordinal) ? "none" : null;
                entry["thinkingLevelMap"] = map;
            }
            models.Add((JsonNode)entry);
        }
        return models;
    }

    private static JsonObject ChatCompat(bool reasoning) => new()
    {
        ["supportsStore"] = false,
        ["supportsDeveloperRole"] = false,
        ["supportsReasoningEffort"] = reasoning,
        ["supportsStrictMode"] = false,
        ["maxTokensField"] = "max_tokens",
    };
}
