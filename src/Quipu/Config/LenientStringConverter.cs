using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Quipu.Config;

/// <summary>
/// Reads JSON numbers and booleans into string properties, so <c>"gpuLayers": 99</c> and
/// <c>"args": ["--top-k", 20]</c> work the same as their quoted forms (the YAML side already accepts both).
/// </summary>
public sealed class LenientStringConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => System.Text.Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan),
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            JsonTokenType.Null => null,
            _ => throw new JsonException($"Expected a string, number or boolean, got {reader.TokenType}"),
        };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}
