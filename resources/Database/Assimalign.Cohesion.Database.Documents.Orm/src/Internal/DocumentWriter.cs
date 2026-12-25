using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm.Internal;

/// <summary>
/// Writes the values that the client cannot send itself as JSON.
/// </summary>
internal static class DocumentWriter
{
    // A request can have 16 MiB. The database takes longer for each document of a much larger statement.
    private const int maxRows = 1_000;
    private const int maxLength = 4 * 1024 * 1024;

    public static JsonElement ToElement(object? value) => JsonElement.Parse(JsonText.Write(value).Span);

    /// <summary>
    /// Writes rows as arrays of which each one fits into a request.
    /// </summary>
    /// <param name="rows">The rows.</param>
    /// <returns>The arrays, each with the number of its rows.</returns>
    public static IEnumerable<(JsonElement Rows, int Count)> ToElements(IEnumerable<object?[]> rows)
    {
        ArrayBufferWriter<byte> buffer = new();
        int count = 0;
        foreach (ReadOnlyMemory<byte> row in rows.Select(JsonText.Write))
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
}
