using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Writes the values for the database as JSON.
/// </summary>
internal static class JsonText
{
    // The default would write every character outside of ASCII with six others, which only a web page needs.
    private static readonly JsonWriterOptions _options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Writes a value.
    /// </summary>
    /// <param name="value">A text, a number, a bool, a value that was read, an array of these, or an object as its fields.</param>
    /// <returns>The JSON.</returns>
    public static ReadOnlyMemory<byte> Write(object? value)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer, _options))
        {
            Write(writer, value);
        }

        return buffer.WrittenMemory;
    }

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;

            case string text:
                writer.WriteStringValue(text);
                break;

            case bool isTrue:
                writer.WriteBooleanValue(isTrue);
                break;

            case double number:
                writer.WriteNumberValue(number);
                break;

            case float number:
                writer.WriteNumberValue(number);
                break;

            case JsonElement stored:
                stored.WriteTo(writer);
                break;

            case object?[] items:
                writer.WriteStartArray();
                Array.ForEach(items, item => Write(writer, item));
                writer.WriteEndArray();
                break;

            case IEnumerable<KeyValuePair<string, object?>> fields:
                writer.WriteStartObject();
                foreach ((string name, object? field) in fields)
                {
                    writer.WritePropertyName(name);
                    Write(writer, field);
                }

                writer.WriteEndObject();
                break;

            default:
                writer.WriteNumberValue(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
                break;
        }
    }
}
