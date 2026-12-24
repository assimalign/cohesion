using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Assimalign.Cohesion.Database.Documents.Orm.Internal;

/// <summary>
/// Writes values as JSON.
/// </summary>
internal static class DocumentWriter
{
    // The default would write every character outside of ASCII with six others, which only a web page needs.
    private static readonly JsonWriterOptions _options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static JsonElement ToElement(object? value) => ToElement(writer => Write(writer, value));

    public static JsonElement ToElement(Action<Utf8JsonWriter> write)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer, _options))
        {
            write(writer);
        }

        return JsonElement.Parse(buffer.WrittenSpan);
    }

    /// <summary>
    /// Writes a value that is ready to be sent, or an array of such values.
    /// </summary>
    /// <param name="writer">The writer.</param>
    /// <param name="value">The value.</param>
    public static void Write(Utf8JsonWriter writer, object? value)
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

            case object?[] items:
                writer.WriteStartArray();
                Array.ForEach(items, item => Write(writer, item));
                writer.WriteEndArray();
                break;

            default:
                writer.WriteNumberValue(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
                break;
        }
    }

    /// <summary>
    /// Writes an object whose fields can be inside of others.
    /// </summary>
    /// <param name="writer">The writer.</param>
    /// <param name="fields">The names that lead to each field, and its value.</param>
    /// <param name="depth">The number of names that lead to the object itself.</param>
    public static void WriteObject(Utf8JsonWriter writer, IEnumerable<(string[] Names, object? Value)> fields, int depth = 0)
    {
        writer.WriteStartObject();
        foreach (var field in fields.GroupBy(field => field.Names[depth]))
        {
            writer.WritePropertyName(field.Key);
            if (field.First() is var (names, value) && names.Length == depth + 1)
            {
                Write(writer, value);
            }
            else
            {
                WriteObject(writer, field, depth + 1);
            }
        }

        writer.WriteEndObject();
    }
}
