using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal static class ValueFormatter
{
    private const string nullText = "NULL";

    // DocumentConnection already parsed whole documents and retained owned JsonElements.
    public static string Pretty(JsonElement document)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            document.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string Format(object? value)
    {
        switch (value)
        {
            case null:
                return nullText;
            case string text:
                return text;
            case bool flag:
                return flag ? "true" : "false";
            case byte[] bytes:
                return Bytes.ToDisplay(bytes);
            case ReadOnlyMemory<byte> memory:
                return Bytes.ToDisplay(memory.Span);
            case Memory<byte> memory:
                return Bytes.ToDisplay(memory.Span);
            case JsonElement element:
                return element.ValueKind == JsonValueKind.String ? element.GetString() ?? nullText : element.GetRawText();
            case DateTime dateTime:
                return dateTime.ToString("O", CultureInfo.InvariantCulture);
            case DateTimeOffset dateTimeOffset:
                return dateTimeOffset.ToString("O", CultureInfo.InvariantCulture);
            case GraphNode node:
                return FormatNode(node);
            case GraphRelationship relationship:
                return FormatRelationship(relationship, null);
            case GraphPath path:
                return FormatPath(path);
            case IReadOnlyDictionary<string, object?> map:
                return FormatMap(map);
            case IFormattable formattable:
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            case IEnumerable sequence:
            {
                var builder = new StringBuilder("[");
                bool first = true;
                foreach (object? item in sequence)
                {
                    if (!first)
                    {
                        builder.Append(", ");
                    }

                    builder.Append(Format(item));
                    first = false;
                }

                return builder.Append(']').ToString();
            }
            default:
                return value.ToString() ?? string.Empty;
        }
    }

    private static string FormatMap(IReadOnlyDictionary<string, object?> map)
    {
        if (map.Count == 0)
        {
            return "{}";
        }

        var builder = new StringBuilder("{");
        bool first = true;
        foreach (var (key, value) in map.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!first)
            {
                builder.Append(", ");
            }

            builder.Append(key).Append(": ").Append(value is string text ? $"'{text}'" : Format(value));
            first = false;
        }

        return builder.Append('}').ToString();
    }

    private static string FormatNode(GraphNode node)
    {
        var builder = new StringBuilder("(#").Append(node.Id.Value);
        foreach (string label in node.Labels)
        {
            builder.Append(':').Append(label);
        }

        if (node.Properties.Count > 0)
        {
            builder.Append(' ').Append(FormatMap(node.Properties));
        }

        return builder.Append(')').ToString();
    }

    private static string FormatRelationship(GraphRelationship relationship, bool? forward)
    {
        string body = $"[#{relationship.Id.Value}:{relationship.Type}{(relationship.Properties.Count > 0 ? " " + FormatMap(relationship.Properties) : string.Empty)}]";
        return forward switch
        {
            true => $"-{body}->",
            false => $"<-{body}-",
            null => $"(#{relationship.From.Value})-{body}->(#{relationship.To.Value})",
        };
    }

    public static string FormatPath(GraphPath path)
    {
        var builder = new StringBuilder();
        for (int i = 0; i < path.Nodes.Count; i++)
        {
            builder.Append(FormatNode(path.Nodes[i]));
            if (i < path.Relationships.Count)
            {
                GraphRelationship relationship = path.Relationships[i];
                bool forward = relationship.From == path.Nodes[i].Id;
                builder.Append(FormatRelationship(relationship, forward));
            }
        }

        return builder.ToString();
    }
}

internal static class Bytes
{
    private static readonly UTF8Encoding _strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // Catalog sizes use binary units. Upload summaries keep their localized decimal units.
    public static string FormatSize(long bytes, bool binary)
    {
        ReadOnlySpan<string> units = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];
        int divisor = binary ? 1024 : 1000;
        decimal size = bytes;
        int unit = 0;
        while (size >= divisor)
        {
            size /= divisor;
            unit++;
        }
        // Whole bytes take no decimal place.
        return binary
            ? size.ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[unit]
            : $"{size:0.#} {units[unit]}";
    }

    private static bool TryUtf8(ReadOnlySpan<byte> bytes, out string text)
    {
        try
        {
            text = _strictUtf8.GetString(bytes);
            foreach (char c in text)
            {
                if (char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
                {
                    return false;
                }
            }

            return true;
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            return false;
        }
    }

    public static string ToHex(ReadOnlySpan<byte> bytes) => "0x" + Convert.ToHexString(bytes);

    public static string ToDisplay(ReadOnlySpan<byte> bytes)
        => bytes.IsEmpty ? "(empty)" : TryUtf8(bytes, out string text) ? text : ToHex(bytes);
}
