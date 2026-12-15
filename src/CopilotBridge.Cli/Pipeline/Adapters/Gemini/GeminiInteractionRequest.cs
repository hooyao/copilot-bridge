using System.Text.Json.Nodes;
using CopilotBridge.Cli.Pipeline.Routing;

namespace CopilotBridge.Cli.Pipeline.Adapters.Gemini;

/// <summary>Translates native GenerateContent history to stateless Copilot Interaction steps.</summary>
internal static class GeminiInteractionRequest
{
    public static JsonObject Build(JsonObject request, string model, bool stream)
    {
        foreach (var (name, value) in request)
        {
            if (value is null) continue;
            switch (name)
            {
                case "contents":
                case "systemInstruction":
                case "tools":
                case "toolConfig":
                case "generationConfig":
                case "safetySettings" when value is JsonArray { Count: 0 }:
                    break;
                case "model":
                    var id = value.GetValue<string>();
                    if (id != model && id != "models/" + model)
                        throw new GeminiRequestException("The body model must match the model in the URL.");
                    break;
                default:
                    throw new GeminiRequestException($"This gateway does not support the Gemini request field '{name}' with the requested value.");
            }
        }
        if (request["toolConfig"] is { } toolConfig)
            ValidateToolConfig(toolConfig.AsObject());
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
            ["model"] = model,
            ["store"] = false,
            ["stream"] = stream,
            ["input"] = input,
        };
        if (request["systemInstruction"] is { } system)
        {
            var texts = Parts(system.AsObject()).Select(part => StringValue(part?["text"], "systemInstruction text"));
            result["system_instruction"] = string.Join("\n", texts);
        }
        if (request["tools"] is { } toolDeclarations && toolDeclarations.AsArray() is { Count: > 0 } tools)
            result["tools"] = BuildTools(tools);
        if (request["generationConfig"] is { } generation)
        {
            var settings = BuildGenerationConfig(generation.AsObject());
            // Antigravity defaults to 65,536 even for Carbon. Only the
            // Interactions wire contract has this verified ceiling.
            if (model == GeminiModels.Carbon && settings["max_output_tokens"] is JsonValue limit
                && limit.GetValue<int>() > GeminiModels.CarbonMaxOutputTokens)
                settings["max_output_tokens"] = GeminiModels.CarbonMaxOutputTokens;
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
            foreach (var item in declarations)
            {
                if (item is not JsonObject declaration)
                    throw new GeminiRequestException("Each function declaration must be an object.");
                var name = StringValue(declaration["name"], "function declaration name");
                ValidateFunctionDeclaration(declaration);
                var schema = declaration["parametersJsonSchema"]?.DeepClone()
                    ?? NormalizeSchema(declaration["parameters"])
                    ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
                result.Add((JsonNode)new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = name,
                    ["description"] = declaration["description"]?.DeepClone(),
                    ["parameters"] = schema,
                });
            }
        }
        return result;
    }

    private static void ValidateFunctionDeclaration(JsonObject declaration)
    {
        if (declaration["parameters"] is not null && declaration["parametersJsonSchema"] is not null)
            throw new GeminiRequestException("Use one parameter schema per Gemini function declaration.");
        foreach (var (name, value) in declaration)
        {
            if (value is null || name is "name" or "description" or "parameters" or "parametersJsonSchema"
                || name == "behavior" && value.GetValue<string>() is "BLOCKING" or "UNSPECIFIED" or "BEHAVIOR_UNSPECIFIED")
                continue;
            throw new GeminiRequestException($"This gateway does not support the Gemini function declaration field '{name}' with the requested value.");
        }
    }

    private static JsonNode? NormalizeSchema(JsonNode? node)
    {
        if (node is not JsonObject schema) return node?.DeepClone();
        var result = new JsonObject();
        foreach (var (key, child) in schema)
        {
            // Only schema positions use Gemini's enum spelling. Fields such
            // as default, enum, and examples contain user data, not schemas.
            result[key] = (key, child) switch
            {
                ("type", JsonValue literal) when literal.TryGetValue<string>(out var type)
                    => JsonValue.Create(type.ToLowerInvariant()),
                ("properties" or "patternProperties" or "$defs" or "definitions" or "dependentSchemas",
                    JsonObject children) => NormalizeSchemaMap(children),
                ("allOf" or "anyOf" or "oneOf" or "prefixItems" or "items", JsonArray children)
                    => new JsonArray(children.Select(NormalizeSchema).ToArray()),
                ("items" or "additionalItems" or "additionalProperties" or "not" or "contains" or "propertyNames"
                    or "if" or "then" or "else" or "unevaluatedProperties" or "unevaluatedItems", _)
                    => NormalizeSchema(child),
                _ => child?.DeepClone(),
            };
        }
        return result;
    }

    private static JsonObject NormalizeSchemaMap(JsonObject schemas)
    {
        var result = new JsonObject();
        foreach (var (key, schema) in schemas)
            result[key] = NormalizeSchema(schema);
        return result;
    }

    private static JsonObject BuildGenerationConfig(JsonObject generation)
    {
        var result = new JsonObject();
        foreach (var (name, value) in generation)
        {
            if (value is null) continue;
            switch (name)
            {
                case "maxOutputTokens": result["max_output_tokens"] = value.DeepClone(); break;
                case "temperature": result["temperature"] = value.DeepClone(); break;
                case "topP": result["top_p"] = value.DeepClone(); break;
                case "candidateCount" when value.GetValue<int>() == 1:
                case "responseMimeType" when value.GetValue<string>() == "text/plain":
                case "stopSequences" when value is JsonArray { Count: 0 }:
                // Gemini CLI 0.72.1 sends topK:64 by default. Copilot's
                // Interactions endpoint rejects the translated top_k field.
                case "topK" when value.GetValue<int>() == 64:
                    break;
                case "thinkingConfig":
                    foreach (var (option, setting) in value.AsObject())
                    {
                        if (setting is null) continue;
                        switch (option)
                        {
                            case "thinkingLevel":
                                result["thinking_level"] = setting.GetValue<string>().ToLowerInvariant();
                                break;
                            case "includeThoughts":
                                result["thinking_summaries"] = setting.GetValue<bool>() ? "auto" : "none";
                                break;
                            default:
                                throw new GeminiRequestException("Gemini does not support the requested thinking configuration.");
                        }
                    }
                    break;
                default:
                    throw new GeminiRequestException($"Gemini does not support the generation setting '{name}' with the requested value.");
            }
        }
        return result;
    }

    private static void ValidateToolConfig(JsonObject toolConfig)
    {
        foreach (var (name, value) in toolConfig)
        {
            if (value is null) continue;
            if (name != "functionCallingConfig" || value is not JsonObject calling)
                throw new GeminiRequestException("Gemini only supports default Gemini function calling.");
            foreach (var (option, setting) in calling)
            {
                if (setting is null
                    || option == "mode" && setting.GetValue<string>() is "AUTO" or "MODE_UNSPECIFIED"
                    || option == "allowedFunctionNames" && setting is JsonArray { Count: 0 })
                    continue;
                throw new GeminiRequestException("Gemini does not support Gemini function-calling restrictions.");
            }
        }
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
