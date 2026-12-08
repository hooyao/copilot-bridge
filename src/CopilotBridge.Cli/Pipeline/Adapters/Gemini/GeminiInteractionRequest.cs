using System.Text.Json.Nodes;
using CopilotBridge.Cli.Pipeline.Routing;

namespace CopilotBridge.Cli.Pipeline.Adapters.Gemini;

/// <summary>Translates native GenerateContent history to stateless Copilot Interaction steps.</summary>
internal static class GeminiInteractionRequest
{
    public static JsonObject Build(JsonObject request, bool stream)
    {
        var turns = request["contents"]?.AsArray()
            ?? throw new GeminiRequestException("contents must be an array.");
        var input = new JsonArray();
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var turn in turns)
        {
            if (turn is not JsonObject content)
                throw new GeminiRequestException("Each content item must be an object.");
            AppendTurn(content, input, calls);
        }

        var result = new JsonObject
        {
            ["model"] = GeminiNeon.ModelId,
            ["store"] = false,
            ["stream"] = stream,
            ["input"] = input,
        };
        if (request["systemInstruction"] is JsonObject system)
        {
            var texts = Parts(system).Select(part => StringValue(part?["text"], "systemInstruction text"));
            result["system_instruction"] = string.Join("\n", texts);
        }
        if (request["tools"] is JsonArray tools && tools.Count > 0)
            result["tools"] = BuildTools(tools);
        if (request["generationConfig"] is JsonObject generation)
        {
            var settings = BuildGenerationConfig(generation);
            if (settings.Count > 0) result["generation_config"] = settings;
        }
        return result;
    }

    private static void AppendTurn(
        JsonObject content, JsonArray input, Dictionary<string, string> calls)
    {
        var role = content["role"]?.GetValue<string>() ?? "user";
        var stepType = role switch
        {
            "user" => "user_input",
            "model" => "model_output",
            _ => throw new GeminiRequestException($"Unsupported content role '{role}'."),
        };
        var text = new JsonArray();
        foreach (var item in Parts(content))
        {
            if (item is not JsonObject part)
                throw new GeminiRequestException("Each content part must be an object.");

            if (part["thoughtSignature"] is { } signature)
            {
                if (role != "model") throw new GeminiRequestException("Only model parts can carry thought signatures.");
                FlushText(input, stepType, ref text);
                input.Add((JsonNode)new JsonObject
                {
                    ["type"] = "thought",
                    ["signature"] = StringValue(signature, "thoughtSignature"),
                });
            }
            if (part["thought"]?.GetValue<bool>() == true) continue;
            if (part["text"] is { } value)
            {
                text.Add((JsonNode)TextPart(value.GetValue<string>()));
                continue;
            }

            FlushText(input, stepType, ref text);
            if (part["functionCall"] is JsonObject call && role == "model")
            {
                var name = StringValue(call["name"], "functionCall.name");
                var id = StringValue(call["id"], "functionCall.id");
                if (!calls.TryAdd(id, name))
                    throw new GeminiRequestException("Conversation contains a duplicate function call ID.");
                input.Add((JsonNode)new JsonObject
                {
                    ["type"] = "function_call",
                    ["id"] = id,
                    ["name"] = name,
                    ["arguments"] = call["args"]?.AsObject().DeepClone() ?? new JsonObject(),
                });
            }
            else if (part["functionResponse"] is JsonObject reply)
            {
                // Gemini CLI uses a user turn here and Antigravity uses a model turn.
                var id = StringValue(reply["id"], "functionResponse.id");
                var name = StringValue(reply["name"], "functionResponse.name");
                if (!calls.Remove(id, out var calledName) || calledName != name)
                    throw new GeminiRequestException("Function response has no matching call in the conversation.");
                var response = reply["response"]?.AsObject()
                    ?? throw new GeminiRequestException("functionResponse.response must be an object.");
                input.Add((JsonNode)new JsonObject
                {
                    ["type"] = "function_result",
                    ["name"] = name,
                    ["call_id"] = id,
                    ["result"] = new JsonArray(TextPart(response.ToJsonString())),
                });
            }
            else
            {
                throw new GeminiRequestException("Unsupported Gemini content part.");
            }
        }
        FlushText(input, stepType, ref text);
    }

    private static JsonArray BuildTools(JsonArray tools)
    {
        var result = new JsonArray();
        foreach (var tool in tools)
        {
            if (tool is not JsonObject group || group.Count != 1
                || group["functionDeclarations"] is not JsonArray declarations)
                throw new GeminiRequestException("Only local function declarations are supported.");
            foreach (var declaration in declarations)
            {
                var name = StringValue(declaration?["name"], "function declaration name");
                var schema = declaration?["parametersJsonSchema"]?.DeepClone()
                    ?? NormalizeSchema(declaration?["parameters"])
                    ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
                result.Add((JsonNode)new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = name,
                    ["description"] = declaration?["description"]?.DeepClone(),
                    ["parameters"] = schema,
                });
            }
        }
        return result;
    }

    private static JsonNode? NormalizeSchema(JsonNode? node)
    {
        if (node is JsonObject value)
        {
            var result = new JsonObject();
            foreach (var (key, child) in value)
            {
                result[key] = key == "type" && child is JsonValue literal
                    && literal.TryGetValue<string>(out var type)
                    ? JsonValue.Create(type.ToLowerInvariant())
                    : NormalizeSchema(child);
            }
            return result;
        }
        return node is JsonArray array
            ? new JsonArray(array.Select(NormalizeSchema).ToArray())
            : node?.DeepClone();
    }

    private static JsonObject BuildGenerationConfig(JsonObject generation)
    {
        if (generation["candidateCount"]?.GetValue<int>() is > 1)
            throw new GeminiRequestException("Neon supports one candidate per bridge request.");
        var result = new JsonObject();
        Copy(generation, result, "maxOutputTokens", "max_output_tokens");
        Copy(generation, result, "temperature", "temperature");
        Copy(generation, result, "topP", "top_p");
        // Gemini CLI 0.72.1 supplies topK:64 by default. The Interactions
        // gateway rejects top_k, including with the rest of this client's settings.
        if (generation["topK"]?.GetValue<int>() is { } topK && topK != 64)
            throw new GeminiRequestException("Copilot Interactions does not support an explicit topK override.");
        if (generation["thinkingConfig"] is JsonObject thinking)
        {
            if (thinking["thinkingLevel"]?.GetValue<string>() is { } level)
                result["thinking_level"] = level.ToLowerInvariant();
            if (thinking["includeThoughts"]?.GetValue<bool>() == true)
                result["thinking_summaries"] = "auto";
        }
        return result;
    }

    private static void Copy(JsonObject source, JsonObject target, string key, string targetKey)
    {
        if (source[key] is { } value) target[targetKey] = value.DeepClone();
    }

    private static JsonArray Parts(JsonObject content) =>
        content["parts"]?.AsArray() ?? throw new GeminiRequestException("Content must contain a parts array.");

    private static string StringValue(JsonNode? element, string field) =>
        element?.GetValue<string>() is { Length: > 0 } text
            ? text : throw new GeminiRequestException($"{field} is required.");

    private static JsonObject TextPart(string text) => new() { ["type"] = "text", ["text"] = text };

    private static void FlushText(JsonArray input, string stepType, ref JsonArray text)
    {
        if (text.Count == 0) return;
        input.Add((JsonNode)new JsonObject { ["type"] = stepType, ["content"] = text });
        text = new JsonArray();
    }
}

internal sealed class GeminiRequestException(string message) : Exception(message);
