using System.Text.Json;

namespace Quipu.Services;

public static class RequestModel
{
    /// <summary>The top-level "model" string of a JSON request body, without parsing the rest (bodies can hold large images).
    /// null if there is none or the body isn't a JSON object.</summary>
    public static string? Read(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty) return null;
        try
        {
            var reader = new Utf8JsonReader(body);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isModel = reader.ValueTextEquals("model"u8);
                if (!reader.Read()) return null;
                if (isModel) return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                reader.Skip(); // nested objects / arrays, e.g. messages
            }
        }
        catch (JsonException)
        {
            // not JSON (e.g. multipart): no model field
        }
        return null;
    }
}
