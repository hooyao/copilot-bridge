using System.Text.Json;
using System.Text.Json.Serialization;
using CopilotBridge.Cli.Models.Anthropic.Request;

namespace CopilotBridge.Cli.Models.Anthropic.Converters;

internal sealed class InputSchemaConverter : JsonConverter<InputSchema>
{
    public override InputSchema Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var schema = JsonElement.ParseValue(ref reader);
        if (schema.ValueKind != JsonValueKind.Object)
            throw new JsonException("Tool input_schema must be an object.");

        var type = schema.TryGetProperty("type", out var typeValue)
            ? ReadString(typeValue, "type") : "object";
        var properties = schema.TryGetProperty("properties", out var propertyValue)
            && propertyValue.ValueKind != JsonValueKind.Null ? propertyValue : (JsonElement?)null;
        List<string>? required = null;
        if (schema.TryGetProperty("required", out var requiredValue)
            && requiredValue.ValueKind != JsonValueKind.Null)
        {
            if (requiredValue.ValueKind != JsonValueKind.Array)
                throw new JsonException("Tool input_schema.required must be an array.");
            required = new List<string>(requiredValue.GetArrayLength());
            foreach (var name in requiredValue.EnumerateArray())
                required.Add(ReadString(name, "required")!);
        }

        return new InputSchema { Type = type!, Properties = properties, Required = required, Raw = schema };
    }

    public override void Write(Utf8JsonWriter writer, InputSchema value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.Type is not null) writer.WriteString("type", value.Type);
        if (value.Properties is { } properties)
        {
            writer.WritePropertyName("properties");
            properties.WriteTo(writer);
        }
        if (value.Required is { } required)
        {
            writer.WriteStartArray("required");
            foreach (var name in required) writer.WriteStringValue(name);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static string? ReadString(JsonElement value, string field)
    {
        if (value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
            return value.GetString();
        throw new JsonException($"Tool input_schema.{field} must contain a string.");
    }
}
