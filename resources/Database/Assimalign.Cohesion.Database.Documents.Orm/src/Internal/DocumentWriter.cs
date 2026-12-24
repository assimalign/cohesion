using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Assimalign.Cohesion.Database.Documents.Orm.Internal;

/// <summary>
/// Writes the values that the client cannot send itself as JSON.
/// </summary>
internal static class DocumentWriter
{
    // A request can have 16 MiB. The database takes longer for each document of a much larger statement.
    private const int maxRows = 1_000;
    private const int maxLength = 4 * 1024 * 1024;

    // The default would write every character outside of ASCII with six others, which only a web page needs.
    private static readonly JsonWriterOptions _options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static JsonElement ToElement(object? value) => JsonElement.Parse(ToBytes(value).Span);

    /// <summary>
    /// Writes rows as arrays of which each one fits into a request.
    /// </summary>
    /// <param name="rows">The rows.</param>
    /// <returns>The arrays, each with the number of its rows.</returns>
    public static IEnumerable<(JsonElement Rows, int Count)> ToElements(IEnumerable<object?[]> rows)
    {
        ArrayBufferWriter<byte> buffer = new();
        int count = 0;
        foreach (ReadOnlyMemory<byte> row in rows.Select(ToBytes))
        {
            if (count == maxRows || count > 0 && buffer.WrittenCount + row.Length > maxLength)
            {
                yield return Finish();
            }

            buffer.Write(count == 0 ? "["u8 : ","u8);
            buffer.Write(row.Span);
            count++;
        }

        if (count > 0)
        {
            yield return Finish();
        }

        (JsonElement, int) Finish()
        {
            buffer.Write("]"u8);
            var result = (JsonElement.Parse(buffer.WrittenSpan), count);
            buffer.ResetWrittenCount();
            count = 0;
            return result;
        }
    }

    private static ReadOnlyMemory<byte> ToBytes(object? value)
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

            case object?[] items:
                writer.WriteStartArray();
                Array.ForEach(items, item => Write(writer, item));
                writer.WriteEndArray();
                break;

            case Dictionary<string, object?> fields:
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
