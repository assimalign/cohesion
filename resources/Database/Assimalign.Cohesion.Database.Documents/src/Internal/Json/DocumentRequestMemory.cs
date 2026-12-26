using System;
using System.Text.Json;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// Estimates what the JSON of a request needs once it is parsed, with the charge a statement makes
/// for a retained JSON value: 128 bytes, the UTF-8 text and 12 bytes for each token.
/// </summary>
internal static class DocumentRequestMemory
{
    private const int maximumDepth = 256;
    private const int valueBytes = 128;
    private const int tokenBytes = 12;

    // A parameter is a value of its own, under its name in a dictionary.
    private const int parameterBytes = valueBytes + 64;

    // A name in the set that finds a repeated one: the text's header, and the set's entry and slot.
    private const int nameBytes = 64;

    /// <summary>
    /// Measures one document. Its validation holds the names of every object that is still open, so
    /// the most names held at once count too.
    /// </summary>
    /// <param name="json">The document's validated UTF-8 JSON.</param>
    /// <returns>The estimated bytes of the parsed document and the names.</returns>
    internal static long Content(ReadOnlySpan<byte> json)
    {
        long bytes = valueBytes + json.Length, held = 0, mostHeld = 0;
        Span<long> names = stackalloc long[maximumDepth];
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = maximumDepth });
        while (reader.Read())
        {
            bytes += tokenBytes;
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    names[reader.CurrentDepth] = 0;
                    break;
                case JsonTokenType.PropertyName:
                    long name = nameBytes + 2L * reader.ValueSpan.Length;
                    names[reader.CurrentDepth - 1] += name;
                    held += name;
                    mostHeld = Math.Max(mostHeld, held);
                    break;
                case JsonTokenType.EndObject:
                    held -= names[reader.CurrentDepth];
                    break;
            }
        }
        return bytes + mostHeld;
    }

    /// <summary>
    /// Measures the parameters of a statement.
    /// </summary>
    /// <param name="json">The validated UTF-8 JSON object with one member for each parameter.</param>
    /// <returns>The estimated bytes of the parsed values and their names.</returns>
    internal static long Parameters(ReadOnlySpan<byte> json)
    {
        long bytes = json.Length;
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = maximumDepth });
        while (reader.Read())
        {
            bytes += tokenBytes;
            if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName)
            {
                bytes += parameterBytes + 2L * reader.ValueSpan.Length;
            }
        }
        return bytes;
    }
}
