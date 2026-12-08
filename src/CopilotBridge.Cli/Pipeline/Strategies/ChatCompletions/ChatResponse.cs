using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Copilot;

namespace CopilotBridge.Cli.Pipeline.Strategies.ChatCompletions;

internal sealed class ChatResponse(string model, ChatToolCatalog tools, bool codex, bool allowParallelTools = true)
{
    private readonly Dictionary<int, CallFragments> _calls = new();
    private readonly List<DeferredBlock> _deferred = [];
    private readonly JsonObject _usage = new();
    private string? _messageId;
    private string? _finish;
    private int _nextIndex;
    private int? _textIndex;
    public bool Completed { get; private set; }

    public JsonObject ConvertBuffered(JsonObject upstream)
    {
        _messageId = RequireString(upstream, "id");
        ReadUsage(upstream);
        var choice = ReadChoice(upstream) ?? throw InvalidResponse();
        var message = choice["message"]?.AsObject() ?? throw InvalidResponse();
        var finish = RequireString(choice, "finish_reason");
        var stop = StopReason(finish);
        var content = new JsonArray();
        if (ReadString(message, "content") is { Length: > 0 } text)
            content.Add((JsonNode)Text(text));
        var calls = message["tool_calls"]?.AsArray();
        if (ShouldEmitToolCalls(finish, calls?.Count ?? 0))
        {
            foreach (var raw in calls!)
            {
                var call = raw?.AsObject() ?? throw InvalidResponse();
                var function = call["function"]?.AsObject() ?? throw InvalidResponse();
                var (tool, input) = ReadTool(RequireString(function, "name"), RequireString(function, "arguments"));
                content.Add((JsonNode)ToolBlock(tool, RequireString(call, "id"), input));
            }
        }
        return Message(content, stop, Usage());
    }

    public IEnumerable<SseItem<string>> Accept(string data)
    {
        if (Completed) throw InvalidResponse();
        if (data == "[DONE]")
        {
            if (_finish is null || _messageId is null) throw InvalidResponse();
            var stop = StopReason(_finish);
            var emitToolCalls = ShouldEmitToolCalls(_finish, _calls.Count);
            if (_textIndex is { } textIndex)
                yield return BlockStop(textIndex);
            foreach (var block in _deferred)
            {
                if (block is DeferredText text)
                {
                    var deferredIndex = _nextIndex++;
                    yield return BlockStart(deferredIndex, Text(""));
                    yield return BlockDelta(deferredIndex, TextFragment(text.Value.ToString()));
                    yield return BlockStop(deferredIndex);
                    continue;
                }
                if (!emitToolCalls) continue;
                var index = _nextIndex++;
                var call = (CallFragments)block;
                var id = call.Id ?? throw InvalidResponse();
                var (tool, input) = ReadTool(call.Name.ToString(), call.Arguments.ToString());
                // On the IR stream the incremental arguments live in one delta.
                // Codex's outbound adapter dispatches grammar text without JSON
                // quoting when the custom marker is present on the tool block.
                yield return BlockStart(index, ToolBlock(tool, id, new JsonObject()));
                var fragment = tool.Grammar ? input.GetValue<string>() : input.ToJsonString();
                yield return BlockDelta(index, new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = fragment });
                yield return BlockStop(index);
            }
            yield return Event("message_delta", new JsonObject
            {
                ["delta"] = new JsonObject { ["stop_reason"] = stop },
                ["usage"] = Usage(),
            });
            yield return Event("message_stop", new JsonObject());
            Completed = true;
            yield break;
        }

        var item = JsonNode.Parse(data) as JsonObject ?? throw InvalidResponse();
        if (item.ContainsKey("error")) throw InvalidResponse();
        ReadUsage(item);
        if (ReadChoice(item) is not { } selected) yield break;
        if (_finish is not null) throw InvalidResponse();
        if (_messageId is null)
        {
            _messageId = RequireString(item, "id");
            yield return Event("message_start", new JsonObject { ["message"] = Message(new JsonArray(), null, Usage()) });
        }

        var delta = selected["delta"]?.AsObject();
        if (delta is not null)
        {
            if (ReadString(delta, "content") is { Length: > 0 } text)
            {
                if (_deferred.Count > 0)
                {
                    if (_deferred[^1] is not DeferredText buffer)
                    {
                        buffer = new DeferredText();
                        _deferred.Add(buffer);
                    }
                    buffer.Value.Append(text);
                }
                else
                {
                    if (_textIndex is null)
                    {
                        _textIndex = _nextIndex++;
                        yield return BlockStart(_textIndex.Value, Text(""));
                    }
                    yield return BlockDelta(_textIndex.Value, TextFragment(text));
                }
            }
            if (delta["tool_calls"] is JsonArray calls)
                foreach (var node in calls)
                    AccumulateCall(node?.AsObject() ?? throw InvalidResponse());
        }
        _finish = ReadString(selected, "finish_reason");
    }

    private bool ShouldEmitToolCalls(string finish, int count)
    {
        if (finish is "length" or "content_filter") return false;
        if ((finish == "tool_calls") != (count > 0)) throw InvalidResponse();
        if (!allowParallelTools && count > 1)
            throw new UpstreamResponseFailedException("parallel_neon_tool_calls_disallowed");
        return count > 0;
    }

    private void AccumulateCall(JsonObject source)
    {
        if (source["index"]?.GetValue<int>() is not (>= 0 and var index))
            throw InvalidResponse();
        if (!_calls.TryGetValue(index, out var call))
        {
            call = new CallFragments();
            _calls.Add(index, call);
            _deferred.Add(call);
        }
        if (ReadString(source, "id") is { Length: > 0 } id)
        {
            if (call.Id is not null && call.Id != id) throw InvalidResponse();
            call.Id = id;
        }
        if (source["function"] is JsonObject function)
        {
            call.Name.Append(ReadString(function, "name"));
            call.Arguments.Append(ReadString(function, "arguments"));
        }
    }

    private (ChatTool Tool, JsonNode Input) ReadTool(string name, string arguments)
    {
        var tool = tools.ResolveAlias(name);
        var input = JsonNode.Parse(arguments) as JsonObject ?? throw InvalidResponse();
        if (tool.Grammar)
        {
            if (input.Count != 1 || ReadString(input, "input") is not { } text) throw InvalidResponse();
            return (tool, JsonValue.Create(text)!);
        }
        return (tool, input);
    }

    private JsonObject Message(JsonArray content, string? stop, JsonObject usage) => new()
    {
        ["type"] = "message",
        ["id"] = _messageId,
        ["role"] = "assistant",
        ["model"] = model,
        ["content"] = content,
        ["stop_reason"] = stop,
        ["stop_sequence"] = null,
        ["usage"] = usage,
    };

    private static JsonObject? ReadChoice(JsonObject item)
    {
        if (item["choices"] is not JsonArray choices || choices.Count > 1) throw InvalidResponse();
        return choices.Count == 0 ? null :
            choices[0]?.AsObject() ?? throw InvalidResponse();
    }

    private void ReadUsage(JsonObject item)
    {
        if (item["usage"] is not JsonObject usage) return;
        foreach (var (name, value) in usage)
            _usage[name] = value?.DeepClone();
    }

    private JsonObject Usage()
    {
        var prompt = Count(_usage, "prompt_tokens");
        var cached = Math.Min(prompt, Count(_usage["prompt_tokens_details"] as JsonObject, "cached_tokens"));
        var result = new JsonObject
        {
            // Codex's existing T4 usage contract consumes total prompt tokens.
            // Anthropic splits the prompt into separate uncached and cache buckets.
            ["input_tokens"] = codex ? prompt : prompt - cached,
            ["cache_read_input_tokens"] = cached,
            ["output_tokens"] = Count(_usage, "completion_tokens"),
        };
        if (codex)
        {
            var reasoning = Count(_usage["completion_tokens_details"] as JsonObject, "reasoning_tokens");
            result["reasoning_output_tokens"] = reasoning == 0 ? Count(_usage, "reasoning_tokens") : reasoning;
        }
        return result;
    }

    private static long Count(JsonObject? item, string field) =>
        item?[field] is JsonValue value && value.TryGetValue<long>(out var count) && count >= 0 ? count : 0;

    private string StopReason(string reason) => reason switch
    {
        "stop" => "end_turn",
        "tool_calls" => "tool_use",
        "length" => codex ? "max_output_tokens" : "max_tokens",
        "content_filter" => codex ? "content_filter" : "refusal",
        _ => throw InvalidResponse(),
    };

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    private static JsonObject TextFragment(string text) => new() { ["type"] = "text_delta", ["text"] = text };

    private static JsonObject ToolBlock(ChatTool tool, string id, JsonNode input)
    {
        var block = new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = tool.Name, ["input"] = input };
        if (tool.Namespace is not null) block["bridge_tool_namespace"] = tool.Namespace;
        if (tool.Grammar) block["bridge_input_is_grammar_text"] = true;
        return block;
    }

    private static SseItem<string> BlockStart(int index, JsonObject block) =>
        Event("content_block_start", new JsonObject { ["index"] = index, ["content_block"] = block });

    private static SseItem<string> BlockDelta(int index, JsonObject delta) =>
        Event("content_block_delta", new JsonObject { ["index"] = index, ["delta"] = delta });

    private static SseItem<string> BlockStop(int index) =>
        Event("content_block_stop", new JsonObject { ["index"] = index });

    private static SseItem<string> Event(string name, JsonObject value)
    {
        value["type"] = name;
        return new SseItem<string>(value.ToJsonString(), name);
    }

    private static string? ReadString(JsonObject item, string field) =>
        item[field] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string RequireString(JsonObject item, string field) =>
        ReadString(item, field) ?? throw InvalidResponse();

    private static UpstreamResponseFailedException InvalidResponse() =>
        new("invalid_neon_chat_completion");

    private abstract class DeferredBlock;

    private sealed class DeferredText : DeferredBlock
    {
        public StringBuilder Value { get; } = new();
    }

    private sealed class CallFragments : DeferredBlock
    {
        public string? Id { get; set; }
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }
}
