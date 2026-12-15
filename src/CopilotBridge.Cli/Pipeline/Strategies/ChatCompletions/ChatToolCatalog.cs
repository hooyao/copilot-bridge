using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.Anthropic.Request;
using CopilotBridge.Cli.Models.Common;

namespace CopilotBridge.Cli.Pipeline.Strategies.ChatCompletions;

internal sealed class ChatToolCatalog
{
    private readonly Dictionary<string, ChatTool> _byAlias = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChatTool> _historyByAlias = new(StringComparer.Ordinal);
    public JsonArray Definitions { get; } = new();

    public static ChatToolCatalog Build(MessagesRequest request, JsonElement openAi, bool codex)
    {
        var catalog = new ChatToolCatalog();
        foreach (var tool in request.Tools ?? [])
        {
            if (tool.Type is not (null or "custom"))
                throw new ChatRequestException($"Gemini cannot run the provider-hosted tool '{tool.Name}'.");
            var schema = tool.InputSchema switch
            {
                { Raw: { } raw } => ParseNode(raw),
                { } typed => JsonSerializer.SerializeToNode(typed, JsonContext.Default.InputSchema),
                null => null,
            };
            catalog.Add(new ChatTool(tool.Name, null, false), tool.Description, schema, tool.Strict);
        }
        if (codex && openAi.ValueKind == JsonValueKind.Object)
        {
            catalog.AddResponsesTools(Get(openAi, "tools"), null);
            if (Get(openAi, "passthrough_items") is { ValueKind: JsonValueKind.Array } extra)
                foreach (var item in extra.EnumerateArray())
                {
                    var raw = Get(item, "raw");
                    if (ReadString(raw, "type") == "additional_tools")
                        catalog.AddResponsesTools(Get(raw, "tools"), null);
                }
        }
        return catalog;
    }

    public ChatTool ResolveAlias(string alias) => _byAlias.TryGetValue(alias, out var tool)
        ? tool : throw new Copilot.UpstreamResponseFailedException("unknown_neon_tool");

    public void ValidateHistory(ChatTool tool)
    {
        if (_byAlias.TryGetValue(tool.Alias, out var prior) || _historyByAlias.TryGetValue(tool.Alias, out prior))
        {
            if (prior != tool)
                throw new ChatRequestException($"Gemini tool history maps distinct tools to '{tool.Alias}'.");
            return;
        }

        // Disabled tools can remain in history. Only advertised tools can be dispatched.
        _historyByAlias.Add(tool.Alias, tool);
    }

    private void AddResponsesTools(JsonElement tools, string? toolNamespace)
    {
        if (tools.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return;
        if (tools.ValueKind != JsonValueKind.Array)
            throw new ChatRequestException("Codex tools must be an array.");
        foreach (var item in tools.EnumerateArray())
        {
            var type = ReadString(item, "type");
            var name = ReadString(item, "name");
            switch (type)
            {
                case "namespace" when name is not null && toolNamespace is null:
                    AddResponsesTools(Get(item, "tools"), name);
                    break;
                case "function" when name is not null:
                case "custom" when name is not null:
                    var grammar = type == "custom";
                    var schema = grammar ? GrammarSchema() : ParseNode(Get(item, "parameters"));
                    var description = ReadString(item, "description");
                    if (grammar && Get(item, "format") is { ValueKind: JsonValueKind.Object } format)
                        description += "\nRaw input format: " + format.GetRawText();
                    var strict = Get(item, "strict").ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Null or JsonValueKind.Undefined => (bool?)null,
                        _ => throw new ChatRequestException("Codex tool strict must be a boolean."),
                    };
                    Add(new ChatTool(name, toolNamespace, grammar), description, schema, strict);
                    break;
                case "web_search":
                case "web_search_preview":
                case "image_generation":
                    // Codex advertises these as optional capabilities. A forced
                    // choice of any of them is rejected by the request builder.
                    break;
                default:
                    throw new ChatRequestException($"Gemini cannot translate Codex tool type '{type ?? "missing"}'.");
            }
        }
    }

    private void Add(ChatTool tool, string? description, JsonNode? schema, bool? strict)
    {
        if (strict == true)
            throw new ChatRequestException($"Gemini Chat Completions cannot guarantee strict schema enforcement for tool '{tool.Name}'.");
        if (_byAlias.TryGetValue(tool.Alias, out var prior))
        {
            if (prior == tool) return;
            throw new ChatRequestException("Two request tools resolve to the same upstream tool name.");
        }
        _byAlias.Add(tool.Alias, tool);
        var function = new JsonObject
        {
            ["name"] = tool.Alias,
            ["parameters"] = schema ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        };
        if (strict == false) function["strict"] = false;
        if (!string.IsNullOrEmpty(description))
            function["description"] = tool.Namespace is null ? description : $"{tool.Namespace}.{tool.Name}: {description}";
        Definitions.Add((JsonNode)new JsonObject { ["type"] = "function", ["function"] = function });
    }

    private static JsonObject GrammarSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["input"] = new JsonObject { ["type"] = "string", ["description"] = "Raw text for the original tool." },
        },
        ["required"] = new JsonArray("input"),
        ["additionalProperties"] = false,
    };

    internal static JsonElement ReadOpenAi(ProviderExtensions? extensions) =>
        extensions?.ByProvider.TryGetValue(ProviderExtensions.OpenAiNamespace, out var bag) == true
            ? bag : default;

    internal static JsonNode? ParseNode(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? null : JsonNode.Parse(value.GetRawText());

    internal static JsonElement Get(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            ? property : default;

    internal static string? ReadString(JsonElement value, string name) =>
        Get(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
}

internal sealed record ChatTool(string Name, string? Namespace, bool Grammar)
{
    // Keep plain function names intact. A stable, bounded alias lets distinct
    // namespaces use the same name even when they are advertised in later turns.
    public string Alias { get; } = BuildAlias(Name, Namespace);

    private static string BuildAlias(string name, string? toolNamespace)
    {
        var readable = toolNamespace is null ? name : $"{toolNamespace}__{name}";
        if (readable.Length is >= 1 and <= 64 && readable.All(IsToolCharacter))
            return readable;
        var identity = Encoding.UTF8.GetBytes($"{toolNamespace?.Length ?? 0}:{toolNamespace}{name}");
        var digest = Convert.ToHexString(SHA256.HashData(identity).AsSpan(0, 12)).ToLowerInvariant();
        var suffix = new string(name.Take(36).Select(c => IsToolCharacter(c) ? c : '_').ToArray());
        return $"cb_{digest}_{suffix}";
    }

    private static bool IsToolCharacter(char value) => char.IsAsciiLetterOrDigit(value) || value is '_' or '-';
}

internal sealed class ChatRequestException(string message) : Exception(message);
