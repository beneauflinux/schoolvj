using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SchoolVJ.Core;

/// <summary>
/// Reads and writes a <see cref="float"/> that may be infinite or NaN.
///
/// Why this exists: an unbounded <see cref="AnimatedParam"/> has
/// <see cref="float.PositiveInfinity"/> as its limit, and JSON has no literal for
/// that. The built-in <c>JsonNumberHandling.WriteAsString</c> and
/// <c>AllowNamedFloatingPointLiterals</c> cannot be combined on one property - the
/// first makes the reader expect a string token, the second requires a number token
/// - so the two together silently lose every limit.
///
/// This converter keeps ordinary values written as plain numbers, so project files
/// stay readable, and falls back to the strings "Infinity", "-Infinity" and "NaN"
/// only where they are actually needed. Both forms are accepted on read.
/// </summary>
public sealed class NonFiniteFloatConverter : JsonConverter<float>
{
    public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                return reader.GetSingle();

            case JsonTokenType.String:
            {
                string text = reader.GetString() ?? string.Empty;
                if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                    return v;
                throw new JsonException($"'{text}' is not a number.");
            }

            default:
                throw new JsonException($"Unexpected token {reader.TokenType} where a number was expected.");
        }
    }

    public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
    {
        if (float.IsFinite(value)) writer.WriteNumberValue(value);
        else writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
    }

    public override float ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string name = reader.GetString() ?? string.Empty;
        return float.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
            ? v
            : throw new JsonException($"'{name}' is not a number.");
    }

    public override void WriteAsPropertyName(Utf8JsonWriter writer, float value, JsonSerializerOptions options) =>
        writer.WritePropertyName(value.ToString(CultureInfo.InvariantCulture));
}
