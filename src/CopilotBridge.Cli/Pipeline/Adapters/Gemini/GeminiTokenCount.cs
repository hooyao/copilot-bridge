using System.Text.Json.Nodes;
using CopilotBridge.Cli.Pipeline.Routing;

namespace CopilotBridge.Cli.Pipeline.Adapters.Gemini;

/// <summary>Projects the generation prompt onto Copilot's available token-count surface.</summary>
internal static class GeminiTokenCount
{
    public static JsonObject Build(JsonObject interaction)
    {
        var messages = new JsonArray();
        JsonArray? blocks = null;
        string? precedingRole = null;
        foreach (var part in interaction["input"]!.AsArray().OfType<JsonObject>())
        {
            var type = part["type"]!.GetValue<string>();
            if (type == "thought") continue;
            var role = type is "model_output" or "function_call" ? "assistant" : "user";
            if (role != precedingRole)
            {
                blocks = new JsonArray();
                messages.Add((JsonNode)new JsonObject { ["role"] = role, ["content"] = blocks });
                precedingRole = role;
            }

            switch (type)
            {
                case "user_input":
                case "model_output":
                    foreach (var content in part["content"]!.AsArray())
                        blocks!.Add(content?.DeepClone());
                    break;
                case "function_call":
                    blocks!.Add((JsonNode)new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = part["id"]?.DeepClone(),
                        ["name"] = part["name"]?.DeepClone(),
                        ["input"] = part["arguments"]?.DeepClone(),
                    });
                    break;
                case "function_result":
                    blocks!.Add((JsonNode)new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = part["call_id"]?.DeepClone(),
                        ["content"] = part["result"]?.DeepClone(),
                    });
                    break;
            }
        }

        var count = new JsonObject { ["model"] = GeminiNeon.ModelId, ["messages"] = messages };
        if (interaction["system_instruction"] is { } system)
            count["system"] = system.DeepClone();
        if (interaction["tools"] is JsonArray tools)
        {
            count["tools"] = new JsonArray(tools.OfType<JsonObject>().Select(tool =>
            {
                var item = new JsonObject
                {
                    ["name"] = tool["name"]?.DeepClone(),
                    ["input_schema"] = tool["parameters"]?.DeepClone(),
                };
                if (tool["description"] is { } description)
                    item["description"] = description.DeepClone();
                return (JsonNode)item;
            }).ToArray());
        }
        return count;
    }
}
