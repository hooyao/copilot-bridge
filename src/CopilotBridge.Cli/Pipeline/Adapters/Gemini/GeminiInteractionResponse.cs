using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Pipeline.Routing;

namespace CopilotBridge.Cli.Pipeline.Adapters.Gemini;

/// <summary>Shapes Copilot Interaction steps into Gemini Developer API candidates.</summary>
internal sealed class GeminiInteractionResponse(bool includeThoughts = false)
{
    private readonly Dictionary<int, Step> _steps = new();
    private string? _signature;
    private string? _id;
    private bool _hasFunctionCalls;

    public bool Completed { get; private set; }

    public static JsonObject TranslateBuffered(JsonObject interaction, bool includeThoughts = false)
    {
        var response = new GeminiInteractionResponse(includeThoughts) { _id = ReadString(interaction, "id") };
        var parts = new JsonArray();
        var steps = interaction["steps"]?.AsArray();
        if (steps is null && ReadString(interaction, "status") == "incomplete")
            return response.Frame(parts, response.FinishReason(interaction), interaction["usage"]);
        foreach (var node in steps ?? throw InvalidResponse())
        {
            if (node is not JsonObject step) throw InvalidResponse();
            switch (ReadString(step, "type"))
            {
                case "thought":
                    response._signature = ReadString(step, "signature");
                    if (includeThoughts && step["summary"] is JsonArray summary)
                        foreach (var part in summary)
                            parts.Add((JsonNode)ThoughtPart(part));
                    break;
                case "model_output":
                    foreach (var item in step["content"]?.AsArray() ?? throw InvalidResponse())
                        if (item is JsonObject content && ReadString(content, "type") == "text")
                            parts.Add((JsonNode)response.AttachSignature(TextPart(RequireString(content, "text"))));
                    break;
                case "function_call":
                    response._hasFunctionCalls = true;
                    parts.Add((JsonNode)response.AttachSignature(CallPart(step, step["arguments"]?.DeepClone())));
                    break;
                default:
                    throw InvalidResponse();
            }
        }
        return response.Frame(parts, response.FinishReason(interaction), interaction["usage"]);
    }

    public JsonObject? Accept(JsonObject evt)
    {
        if (Completed) throw InvalidResponse();
        switch (ReadString(evt, "event_type"))
        {
            case "interaction.created":
                _id = ReadString(evt["interaction"]?.AsObject() ?? throw InvalidResponse(), "id");
                return null;
            case "interaction.status_update":
                return null;
            case "step.start":
            {
                var step = evt["step"]?.AsObject() ?? throw InvalidResponse();
                if (!_steps.TryAdd(Index(evt), new Step(step))) throw InvalidResponse();
                return null;
            }
            case "step.delta":
                return ApplyDelta(evt);
            case "step.stop":
            {
                if (!_steps.Remove(Index(evt), out var step)) throw InvalidResponse();
                if (ReadString(step.Start, "type") != "function_call") return null;
                var arguments = step.Arguments.Length == 0
                    ? step.Start["arguments"]?.DeepClone()
                    : JsonNode.Parse(step.Arguments.ToString());
                _hasFunctionCalls = true;
                return Frame(new JsonArray(AttachSignature(CallPart(step.Start, arguments))));
            }
            case "interaction.completed":
            {
                var interaction = evt["interaction"]?.AsObject() ?? throw InvalidResponse();
                if (_steps.Count != 0 && ReadString(interaction, "status") != "incomplete")
                    throw InvalidResponse();
                var finish = FinishReason(interaction);
                Completed = true;
                return Frame(null, finish, interaction["usage"]);
            }
            case "interaction.failed":
            case "error":
                throw new UpstreamResponseFailedException("gemini_interaction_failed");
            default:
                throw InvalidResponse();
        }
    }

    private JsonObject? ApplyDelta(JsonObject evt)
    {
        if (!_steps.TryGetValue(Index(evt), out var step)) throw InvalidResponse();
        var delta = evt["delta"]?.AsObject() ?? throw InvalidResponse();
        switch (ReadString(step.Start, "type"), ReadString(delta, "type"))
        {
            case ("thought", "thought_signature"):
                _signature = RequireString(delta, "signature");
                break;
            case ("thought", "thought_summary"):
                return includeThoughts ? Frame(new JsonArray(ThoughtPart(delta["content"]))) : null;
            case ("function_call", "arguments_delta"):
                step.Arguments.Append(RequireString(delta, "arguments"));
                break;
            case ("model_output", "text"):
                return Frame(new JsonArray(AttachSignature(TextPart(RequireString(delta, "text")))));
            default:
                throw InvalidResponse();
        }
        return null;
    }

    private JsonObject Frame(JsonArray? parts, string? finish = null, JsonNode? usage = null)
    {
        var candidate = new JsonObject { ["index"] = 0 };
        if (parts is not null)
            candidate["content"] = new JsonObject { ["role"] = "model", ["parts"] = parts };
        if (finish is not null) candidate["finishReason"] = finish;
        var frame = new JsonObject
        {
            ["candidates"] = new JsonArray(candidate),
            ["modelVersion"] = GeminiNeon.ModelId,
        };
        if (_id is not null) frame["responseId"] = _id;
        if (usage is JsonObject tokens)
        {
            var metadata = new JsonObject();
            CopyUsage(tokens, metadata, "total_input_tokens", "promptTokenCount");
            CopyUsage(tokens, metadata, "total_output_tokens", "candidatesTokenCount");
            CopyUsage(tokens, metadata, "total_thought_tokens", "thoughtsTokenCount");
            CopyUsage(tokens, metadata, "total_tool_use_tokens", "toolUsePromptTokenCount");
            CopyUsage(tokens, metadata, "total_cached_tokens", "cachedContentTokenCount");
            CopyUsage(tokens, metadata, "total_tokens", "totalTokenCount");
            frame["usageMetadata"] = metadata;
        }
        return frame;
    }

    private JsonObject AttachSignature(JsonObject part)
    {
        if (_signature is not null)
        {
            part["thoughtSignature"] = _signature;
            _signature = null;
        }
        return part;
    }

    private static JsonObject CallPart(JsonObject step, JsonNode? arguments)
    {
        if (arguments is not JsonObject) throw InvalidResponse();
        return new JsonObject
        {
            ["functionCall"] = new JsonObject
            {
                ["name"] = RequireString(step, "name"),
                ["id"] = RequireString(step, "id"),
                ["args"] = arguments,
            },
        };
    }

    private static JsonObject TextPart(string text) => new() { ["text"] = text };

    private static JsonObject ThoughtPart(JsonNode? summary)
    {
        if (summary is not JsonObject part || ReadString(part, "type") != "text") throw InvalidResponse();
        return new JsonObject { ["text"] = RequireString(part, "text"), ["thought"] = true };
    }

    private static void CopyUsage(JsonObject source, JsonObject target, string key, string targetKey)
    {
        if (source[key] is JsonValue value && value.TryGetValue<long>(out var count) && count >= 0)
            target[targetKey] = count;
    }

    private string FinishReason(JsonObject interaction) => ReadString(interaction, "status") switch
    {
        "completed" => "STOP",
        // A Gemini candidate stopped normally when it yielded local function
        // calls. Copilot's interaction remains actionable until results arrive.
        "requires_action" when _hasFunctionCalls => "STOP",
        "incomplete" => ReadString(interaction["incomplete_details"]?.AsObject() ?? new JsonObject(), "reason") switch
        {
            "max_output_tokens" => "MAX_TOKENS",
            "content_filter" => "SAFETY",
            _ => "OTHER",
        },
        _ => throw InvalidResponse(),
    };

    private static int Index(JsonObject evt) =>
        evt["index"]?.GetValue<int>() is >= 0 and var index ? index : throw InvalidResponse();

    private static string RequireString(JsonObject node, string key) =>
        ReadString(node, key) ?? throw InvalidResponse();

    private static string? ReadString(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static UpstreamResponseFailedException InvalidResponse() =>
        new("invalid_gemini_interaction_response");

    private sealed record Step(JsonObject Start)
    {
        public StringBuilder Arguments { get; } = new();
    }
}
