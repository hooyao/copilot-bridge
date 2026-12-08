using System.Text.Json;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Pipeline.Strategies.Codex;

namespace CopilotBridge.Cli.Pipeline.Adapters.Codex;

/// <summary>Buffered T4: Anthropic-shaped response IR to a Responses object.</summary>
internal static class BufferedAnthropicToResponses
{
    private const string GrammarMarker = "bridge_input_is_grammar_text";
    private const string NamespaceMarker = "bridge_tool_namespace";
    private const string CustomToolCallIdMarker = "bridge_custom_tool_call_id";
    // A text block stamped with this marker is a hosted web_search_call carrier (see
    // buffered T3): re-emit it as a web_search_call output item, not an empty message.
    private const string WebSearchMarker = "bridge_web_search_call";

    public static byte[]? TryTranslate(byte[] body)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || ReadString(root, "type") != "message")
                return null;

            if (!root.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.Array)
                throw InvalidIr();

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("id", ReadString(root, "id") ?? "resp_bridge");
                writer.WriteString("object", "response");
                var stopReason = ReadString(root, "stop_reason");
                var incompleteReason = ResponsesTerminalReason.FromStopReason(stopReason);
                writer.WriteString("status", incompleteReason is not null || stopReason == "max_tokens" ? "incomplete" : "completed");
                if (incompleteReason is not null)
                {
                    writer.WriteStartObject("incomplete_details");
                    writer.WriteString("reason", incompleteReason);
                    writer.WriteEndObject();
                }
                writer.WriteString("model", ReadString(root, "model") ?? "unknown");
                writer.WritePropertyName("output");
                writer.WriteStartArray();

                var outputIndex = 0;
                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind != JsonValueKind.Object)
                        continue;

                    switch (ReadString(block, "type"))
                    {
                        case "text":
                            WriteTextItem(writer, block, outputIndex++);
                            break;
                        case "tool_use":
                            WriteToolItem(writer, block, outputIndex++);
                            break;
                    }
                }

                writer.WriteEndArray();
                WriteUsage(writer, root);
                writer.WriteEndObject();
            }
            return buffer.ToArray();
        }
    }

    private static void WriteTextItem(Utf8JsonWriter writer, JsonElement block, int index)
    {
        // A text block carrying the web-search marker is a hosted web_search_call
        // carrier — re-emit the original web_search_call output item verbatim (with its
        // `action`), not an empty assistant message.
        if (block.TryGetProperty(WebSearchMarker, out var wsItem)
            && wsItem.ValueKind == JsonValueKind.Object)
        {
            wsItem.WriteTo(writer);
            return;
        }

        var text = ReadString(block, "text") ?? throw InvalidIr();
        writer.WriteStartObject();
        writer.WriteString("type", "message");
        writer.WriteString("id", $"item_{index}");
        writer.WriteString("role", "assistant");
        writer.WriteString("status", "completed");
        writer.WritePropertyName("content");
        writer.WriteStartArray();
        writer.WriteStartObject();
        writer.WriteString("type", "output_text");
        writer.WriteString("text", text);
        writer.WritePropertyName("annotations");
        writer.WriteStartArray();
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteToolItem(Utf8JsonWriter writer, JsonElement block, int index)
    {
        var callId = ReadRequiredString(block, "id");
        var name = ReadRequiredString(block, "name");
        if (!block.TryGetProperty("input", out var input))
            throw InvalidIr();

        var custom = block.TryGetProperty(GrammarMarker, out var grammar)
            && grammar.ValueKind == JsonValueKind.True;

        writer.WriteStartObject();
        writer.WriteString("type", custom ? "custom_tool_call" : "function_call");
        // A custom_tool_call's id MUST begin with `ctc` or Copilot 400s the echo turn.
        // Prefer the real upstream id T3 captured on the marker — but validate the `ctc`
        // prefix HERE too (not only at T3's capture): a malformed/replayed IR whose
        // marker is non-conforming (e.g. `item_1`) must fall back to the synthesized
        // ctc_ id, never emit the bad value. Else synthesize a deterministic `ctc_` id
        // from the call_id. A plain function/message item keeps the item_N id (T2
        // rebuilds it without an id, so it never leaks upstream).
        writer.WriteString("id", custom
            ? (ReadString(block, CustomToolCallIdMarker) is { Length: > 0 } realId
                && realId.StartsWith("ctc", StringComparison.Ordinal)
                ? realId
                : SynthesizeCtcId(callId))
            : $"item_{index}");
        writer.WriteString("call_id", callId);
        if (ReadString(block, NamespaceMarker) is { Length: > 0 } toolNamespace)
            writer.WriteString("namespace", toolNamespace);
        writer.WriteString("name", name);
        if (custom)
        {
            if (input.ValueKind != JsonValueKind.String)
                throw InvalidIr();
            writer.WriteString("input", input.GetString());
        }
        else
        {
            if (input.ValueKind != JsonValueKind.Object)
                throw InvalidIr();
            writer.WriteString("arguments", input.GetRawText());
            if (block.TryGetProperty(BufferedResponsesToAnthropic.EncryptedArgumentsMarker, out var encryptedArguments)
                && encryptedArguments.ValueKind == JsonValueKind.Array)
            {
                writer.WritePropertyName("encrypted_function_args");
                encryptedArguments.WriteTo(writer);
            }
        }
        writer.WriteString("status", "completed");
        writer.WriteEndObject();
    }

    private static void WriteUsage(Utf8JsonWriter writer, JsonElement root)
    {
        var input = 0L;
        var output = 0L;
        var cached = 0L;
        var reasoning = 0L;
        if (root.TryGetProperty("usage", out var usage)
            && usage.ValueKind == JsonValueKind.Object)
        {
            input = ReadNonNegativeInt64(usage, "input_tokens");
            output = ReadNonNegativeInt64(usage, "output_tokens");
            cached = ReadNonNegativeInt64(usage, "cache_read_input_tokens");
            reasoning = ReadNonNegativeInt64(usage, "reasoning_output_tokens");
        }

        writer.WritePropertyName("usage");
        writer.WriteStartObject();
        writer.WriteNumber("input_tokens", input);
        writer.WritePropertyName("input_tokens_details");
        writer.WriteStartObject();
        writer.WriteNumber("cached_tokens", cached);
        writer.WriteEndObject();
        writer.WriteNumber("output_tokens", output);
        writer.WritePropertyName("output_tokens_details");
        writer.WriteStartObject();
        writer.WriteNumber("reasoning_tokens", reasoning);
        writer.WriteEndObject();
        writer.WriteNumber("total_tokens", input + output);
        writer.WriteEndObject();
    }

    private static string ReadRequiredString(JsonElement element, string property) =>
        ReadString(element, property) is { Length: > 0 } value ? value : throw InvalidIr();

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Deterministically synthesize a <c>ctc_</c>-prefixed id for a custom_tool_call
    /// when no real upstream id was captured. Mirrors the streaming T4 fallback: the
    /// call_id (unique per call) makes it stable and collision-free without an RNG, and
    /// Copilot only checks the <c>ctc</c> prefix on the echoed id, not the exact value.
    /// </summary>
    private static string SynthesizeCtcId(string callId)
    {
        var suffix = callId.StartsWith("call_", StringComparison.Ordinal)
            ? callId["call_".Length..]
            : callId;
        return suffix.Length > 0 ? "ctc_" + suffix : "ctc_bridge";
    }

    private static long ReadNonNegativeInt64(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt64(out var number)
            ? Math.Max(0, number)
            : 0;

    private static UpstreamResponseFailedException InvalidIr() =>
        new("invalid_buffered_ir");
}
