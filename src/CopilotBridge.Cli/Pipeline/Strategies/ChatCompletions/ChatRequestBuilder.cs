using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Pipeline.Routing;

namespace CopilotBridge.Cli.Pipeline.Strategies.ChatCompletions;

internal static class ChatRequestBuilder
{
    private static readonly string[] UnsupportedSamplingControls =
        ["top_k", "min_p", "seed", "logit_bias", "frequency_penalty", "presence_penalty"];

    public static (JsonObject Body, ChatToolCatalog Tools, string? Effort) Build(
        MessagesRequest request, bool codex)
    {
        var bag = ChatToolCatalog.ReadOpenAi(request.ProviderExtensions);
        var format = ChatToolCatalog.Get(ChatToolCatalog.Get(bag, "text"), "format");
        if (request.OutputConfig?.Format is not null
            || (format.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                && ChatToolCatalog.ReadString(format, "type") != "text"))
            throw new ChatRequestException("Gemini Chat Completions does not support structured output formats.");
        ValidateHistoryAndReasoning(request, bag);
        var tools = ChatToolCatalog.Build(request, bag, codex);
        var messages = BuildMessages(request, bag, tools);
        var result = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = messages,
            ["stream"] = request.Stream == true,
        };
        if (request.Stream == true)
            result["stream_options"] = new JsonObject { ["include_usage"] = true };
        if (request.MaxTokens > 0) result["max_tokens"] = request.MaxTokens;
        ApplySampling(request, ChatToolCatalog.Get(bag, "request_extra"), result);

        if (tools.Definitions.Count > 0)
            result["tools"] = tools.Definitions;
        if (ToolChoice(request.ToolChoice, ChatToolCatalog.Get(bag, "tool_choice")) is { } choice)
            result["tool_choice"] = choice;
        var disableParallel = request.ToolChoice switch
        {
            ToolChoiceAuto auto => auto.DisableParallelToolUse,
            ToolChoiceAny any => any.DisableParallelToolUse,
            ToolChoiceTool selected => selected.DisableParallelToolUse,
            _ => null,
        };
        if (tools.Definitions.Count > 0)
        {
            if (disableParallel is { } disable)
                result["parallel_tool_calls"] = !disable;
            else if (ChatToolCatalog.Get(bag, "parallel_tool_calls") is { ValueKind: JsonValueKind.True or JsonValueKind.False } parallel)
                result["parallel_tool_calls"] = parallel.GetBoolean();
        }

        var effort = request.OutputConfig?.Effort?.ToLowerInvariant();
        if (effort is not null)
        {
            if (effort is not ("low" or "medium" or "high")
                && (effort != "xhigh" || request.Model == GeminiModels.Carbon))
                throw new ChatRequestException($"Unsupported reasoning effort '{effort}' for {request.Model}.");
            result["reasoning_effort"] = effort;
        }
        return (result, tools, effort);
    }

    private static void ApplySampling(MessagesRequest request, JsonElement extra, JsonObject result)
    {
        var stop = ChatToolCatalog.Get(extra, "stop");
        if (request.StopSequences is { Count: > 0 }
            || HasValue(extra, "stop_sequences")
            || (stop.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                && (stop.ValueKind != JsonValueKind.Array || stop.GetArrayLength() != 0)))
            throw new ChatRequestException("Gemini Chat Completions cannot report which custom stop sequence matched.");

        if (request.TopK is not null)
            throw new ChatRequestException("Gemini Chat Completions does not support top_k.");
        foreach (var field in UnsupportedSamplingControls)
        {
            if (HasValue(extra, field))
                throw new ChatRequestException($"Gemini Chat Completions does not support the sampling control '{field}'.");
        }

        var temperature = request.Temperature ?? ReadSamplingNumber(extra, "temperature");
        var topP = request.TopP ?? ReadSamplingNumber(extra, "top_p");
        if (temperature is { } t)
        {
            if (!double.IsFinite(t) || t is < 0 or > 2)
                throw new ChatRequestException("temperature must be between 0 and 2.");
            result["temperature"] = t;
        }
        if (topP is { } p)
        {
            if (!double.IsFinite(p) || p is < 0 or > 1)
                throw new ChatRequestException("top_p must be between 0 and 1.");
            result["top_p"] = p;
        }
    }

    private static double? ReadSamplingNumber(JsonElement extra, string field)
    {
        var value = ChatToolCatalog.Get(extra, field);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        throw new ChatRequestException($"The sampling control '{field}' must be a number.");
    }

    private static void ValidateHistoryAndReasoning(MessagesRequest request, JsonElement bag)
    {
        var extra = ChatToolCatalog.Get(bag, "request_extra");
        if (ChatToolCatalog.Get(bag, "store").ValueKind == JsonValueKind.True
            || HasValue(extra, "previous_response_id")
            || HasValue(extra, "conversation")
            || ChatToolCatalog.Get(extra, "background").ValueKind == JsonValueKind.True)
        {
            throw new ChatRequestException("Gemini Chat Completions is stateless. Send the full conversation history without server-side state or background execution.");
        }

        var scope = ChatToolCatalog.Get(bag, "reasoning_context");
        if (scope.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            && (scope.ValueKind != JsonValueKind.String || scope.GetString() != "all_turns"))
            throw new ChatRequestException("Gemini Chat Completions does not support a custom reasoning context scope.");
        if (ChatToolCatalog.ReadString(bag, "reasoning_summary") is not (null or "auto" or "none")
            || ChatToolCatalog.Get(bag, "reasoning_extra") is { ValueKind: JsonValueKind.Object } options
                && options.EnumerateObject().Any(option => option.Value.ValueKind != JsonValueKind.Null))
            throw new ChatRequestException("Gemini Chat Completions does not support the requested reasoning summary or extension.");

        if (request.Thinking is ThinkingConfigEnabled or ThinkingConfigDisabled
            or ThinkingConfigAdaptive { Display: not (null or "omitted") }
            || request.OutputConfig?.TaskBudget is not null)
            throw new ChatRequestException("Gemini Chat Completions supports adaptive reasoning effort without an explicit thinking budget, display, or disable override.");
        // Claude Code sends keep-all thinking as a default. Foreign reasoning
        // is already excluded from replay, and this default does not edit text or tools.
        if (request.ContextManagement?.Edits?.Any(edit =>
                edit is not ClearThinking20251015Edit { Keep: { ValueKind: JsonValueKind.String } keep }
                || keep.GetString() != "all") == true)
            throw new ChatRequestException("Gemini Chat Completions does not support the requested context-management edits.");
    }

    private static bool HasValue(JsonElement source, string field) =>
        ChatToolCatalog.Get(source, field).ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static JsonArray BuildMessages(
        MessagesRequest request, JsonElement bag, ChatToolCatalog tools)
    {
        var history = new ChatHistory(tools);
        foreach (var part in request.System ?? [])
        {
            var origin = ChatToolCatalog.ReadOpenAi(part.ProviderExtensions);
            if (ChatToolCatalog.Get(origin, "responses_system_group").ValueKind == JsonValueKind.Undefined)
                history.AppendText("system", part.Text);
        }
        var ordered = ReadOrderedItems(bag);
        for (var i = 0; i <= request.Messages.Count; i++)
        {
            if (ordered.TryGetValue(i, out var atPosition))
            {
                foreach (var item in atPosition)
                    ApplyOrderedItem(history, item);
            }
            if (i == request.Messages.Count) break;
            var message = request.Messages[i];
            foreach (var block in message.Content)
            {
                switch (block)
                {
                    case TextBlockParam text:
                        history.AppendText(message.Role, text.Text);
                        break;
                    case ToolUseBlockParam call when message.Role == Role.Assistant:
                        history.AppendCall(call);
                        break;
                    case ToolResultBlockParam output when message.Role == Role.User:
                        history.AppendResult(output.ToolUseId, ReadResult(output.Content));
                        break;
                    case ThinkingBlockParam or RedactedThinkingBlockParam:
                        // Reasoning data from other protocols cannot be replayed on Chat.
                        break;
                    default:
                        throw new ChatRequestException("Gemini Chat Completions supports text and local tool history.");
                }
            }
        }
        return history.Messages;
    }

    private static Dictionary<int, List<JsonElement>> ReadOrderedItems(JsonElement bag)
    {
        var grouped = new Dictionary<int, List<JsonElement>>();
        if (ChatToolCatalog.Get(bag, "passthrough_items").ValueKind != JsonValueKind.Array)
            return grouped;
        foreach (var value in ChatToolCatalog.Get(bag, "passthrough_items").EnumerateArray())
        {
            if (!ChatToolCatalog.Get(value, "after").TryGetInt32(out var at))
                throw new ChatRequestException("Codex history has an invalid input position.");
            if (!grouped.TryGetValue(at, out var items))
            {
                items = new List<JsonElement>();
                grouped.Add(at, items);
            }
            items.Add(ChatToolCatalog.Get(value, "raw"));
        }
        return grouped;
    }

    private static void ApplyOrderedItem(ChatHistory history, JsonElement item)
    {
        var kind = ChatToolCatalog.ReadString(item, "type");
        switch (kind)
        {
            case "additional_tools":
                // This declaration is represented in the request's Chat tool list.
                return;
            case "reasoning":
                // Responses keeps summary-only and ID-only reasoning in its
                // ordered replay bag. Chat discards it like encrypted reasoning.
                return;
            case "message" when ChatToolCatalog.ReadString(item, "role") is "developer" or "system":
                var parts = ChatToolCatalog.Get(item, "content");
                if (parts.ValueKind != JsonValueKind.Array)
                    throw new ChatRequestException("Codex system content must contain text parts.");
                foreach (var part in parts.EnumerateArray())
                    history.AppendText("system", ChatToolCatalog.ReadString(part, "text")
                        ?? throw new ChatRequestException("Codex system content must contain text parts."));
                return;
            case "custom_tool_call":
                history.AppendCall(
                    new ChatTool(Required(item, "name"), ChatToolCatalog.ReadString(item, "namespace"), true),
                    Required(item, "call_id"),
                    GrammarArgument(Required(item, "input")));
                return;
            case "custom_tool_call_output":
                history.AppendResult(Required(item, "call_id"), ReadResult(ChatToolCatalog.Get(item, "output")));
                return;
            default:
                throw new ChatRequestException($"Gemini cannot translate Codex input item '{kind ?? "missing"}'.");
        }
    }

    private static string ReadResult(JsonElement? payload)
    {
        if (payload is null || payload.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return "";
        var content = payload.Value;
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind == JsonValueKind.Array)
        {
            return string.Join("\n", content.EnumerateArray().Select(part =>
                ChatToolCatalog.ReadString(part, "type") is "text" or "input_text" or "output_text"
                && ChatToolCatalog.ReadString(part, "text") is { } text
                    ? text : throw new ChatRequestException("Gemini tool results must contain supported text content.")));
        }
        return content.GetRawText();
    }

    private static string Required(JsonElement item, string field) =>
        ChatToolCatalog.ReadString(item, field)
        ?? throw new ChatRequestException($"Codex custom tool history is missing '{field}'.");

    private static string GrammarArgument(string? text) => new JsonObject { ["input"] = text }.ToJsonString();

    private static JsonNode? ToolChoice(ToolChoice? claude, JsonElement codex)
    {
        if (claude is not null)
        {
            return claude switch
            {
                ToolChoiceAuto => JsonValue.Create("auto"),
                ToolChoiceAny => JsonValue.Create("required"),
                ToolChoiceNone => JsonValue.Create("none"),
                ToolChoiceTool selected => ForcedTool(new ChatTool(selected.Name, null, false)),
                _ => throw new ChatRequestException("Unsupported Claude Code tool choice."),
            };
        }
        if (codex.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (codex.ValueKind == JsonValueKind.String && codex.GetString() is "auto" or "none" or "required")
            return JsonValue.Create(codex.GetString());
        if (ChatToolCatalog.ReadString(codex, "type") is "function" or "custom"
            && ChatToolCatalog.ReadString(codex, "name") is { } name)
            return ForcedTool(new ChatTool(name, ChatToolCatalog.ReadString(codex, "namespace"), false));
        throw new ChatRequestException("Gemini cannot run the requested Codex tool choice.");
    }

    private static JsonObject ForcedTool(ChatTool tool) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject { ["name"] = tool.Alias },
    };

    private sealed class ChatHistory(ChatToolCatalog catalog)
    {
        private readonly HashSet<string> _unmatchedCalls = new(StringComparer.Ordinal);
        private JsonObject? _current;
        private string? _previousRole;
        public JsonArray Messages { get; } = new();

        public void AppendText(string role, string text)
        {
            if (role is not ("system" or "assistant" or "user"))
                throw new ChatRequestException($"Unsupported message role '{role}'.");
            var item = StartOrContinue(role);
            item["content"] = item["content"] is JsonValue current
                ? current.GetValue<string>() + "\n" + text : text;
        }

        public void AppendCall(ToolUseBlockParam call)
        {
            var extensions = ChatToolCatalog.ReadOpenAi(call.ProviderExtensions);
            var tool = new ChatTool(call.Name, ChatToolCatalog.ReadString(extensions, "namespace"),
                ChatToolCatalog.Get(extensions, "grammar_text_arguments").ValueKind == JsonValueKind.True);
            var arguments = tool.Grammar
                ? GrammarArgument(call.Input.ValueKind == JsonValueKind.String
                    ? call.Input.GetString() : call.Input.GetRawText())
                : call.Input.GetRawText();
            AppendCall(tool, call.Id, arguments);
        }

        public void AppendCall(ChatTool tool, string id, string arguments)
        {
            catalog.ValidateHistory(tool);
            if (!_unmatchedCalls.Add(id))
                throw new ChatRequestException("Gemini conversation contains a duplicate tool call ID.");
            var item = StartOrContinue("assistant");
            if (item["tool_calls"] is not JsonArray calls)
            {
                calls = new JsonArray();
                item["tool_calls"] = calls;
            }
            calls.Add((JsonNode)new JsonObject
            {
                ["id"] = id,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = tool.Alias, ["arguments"] = arguments },
            });
        }

        public void AppendResult(string callId, string output)
        {
            if (!_unmatchedCalls.Remove(callId))
                throw new ChatRequestException("Tool result has no matching call in the Gemini conversation.");
            _current = null;
            _previousRole = null;
            Messages.Add((JsonNode)new JsonObject
            {
                ["role"] = "tool",
                ["tool_call_id"] = callId,
                ["content"] = output,
            });
        }

        private JsonObject StartOrContinue(string role)
        {
            if (_current is not null && _previousRole == role)
                return _current;
            _previousRole = role;
            _current = new JsonObject { ["role"] = role, ["content"] = null };
            Messages.Add((JsonNode)_current);
            return _current;
        }
    }
}
