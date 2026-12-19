using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using System.Text.Unicode;

// Deviates from the repo RootNamespace rule per design decision: linked source keeps the
// Hosting namespace in every consumer (general-rules.md, Shared source).
namespace Assimalign.Cohesion.Hosting.Internal;

/// <summary>
/// The rules every development file's JSON follows, for the hosts' file types
/// (<c>WebDevelopmentFile</c>, <c>DatabaseDevelopmentFile</c>) and the manifest.
/// </summary>
/// <remarks>
/// Each file carries its own <c>"schema"</c> number, so web.json and database.json version
/// separately from the manifest. Strings are at most 512 characters.
/// </remarks>
internal static class DevelopmentFileFormat
{
    internal const int MaxStringLength = 512;

    /// <summary>
    /// Formats a bound endpoint as <c>scheme://address:port</c>, writing loopback for a wildcard
    /// address.
    /// </summary>
    internal static string FormatEndpoint(string scheme, IPEndPoint endpoint)
    {
        IPAddress address = endpoint.Address;
        if (address.Equals(IPAddress.Any)) { address = IPAddress.Loopback; }
        if (address.Equals(IPAddress.IPv6Any)) { address = IPAddress.IPv6Loopback; }
        return $"{scheme}://{new IPEndPoint(address, endpoint.Port)}";
    }

    /// <summary>
    /// Parses a document no larger than <paramref name="maxBytes"/>, valid UTF-8, without duplicate
    /// properties, whose root object carries <c>"schema": <paramref name="schema"/></c>.
    /// The caller disposes <paramref name="document"/>.
    /// </summary>
    internal static bool TryOpen(ReadOnlyMemory<byte> utf8, int maxBytes, int schema, [NotNullWhen(true)] out JsonDocument? document)
    {
        document = null;
        if (utf8.Length > maxBytes || !Utf8.IsValid(utf8.Span))
        {
            return false;
        }

        try
        {
            document = JsonDocument.Parse(utf8, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Duplicate-property validation also decodes escaped property names.
            return false;
        }

        JsonElement root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && TryInteger(root, "schema", out int version) && version == schema)
        {
            return true;
        }

        document.Dispose();
        document = null;
        return false;
    }

    internal static bool TryInteger(JsonElement parent, string name, out int value)
    {
        value = 0;
        return parent.TryGetProperty(name, out JsonElement item)
            && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out value);
    }

    internal static bool TryString(JsonElement parent, string name, out string? value, bool optional = false)
    {
        value = null;
        if (!parent.TryGetProperty(name, out JsonElement item))
        {
            return optional;
        }

        return TryText(item, out value);
    }

    private static bool TryText(JsonElement item, [NotNullWhen(true)] out string? value)
    {
        try
        {
            value = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            return value is { Length: <= MaxStringLength };
        }
        catch (InvalidOperationException)
        {
            // GetString rejects unpaired surrogate escapes when decoding a JSON string.
            value = null;
            return false;
        }
    }

    internal static bool TryArray(JsonElement parent, string name, int limit, out JsonElement items)
        => parent.TryGetProperty(name, out items) && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() <= limit;

    internal static bool TryStrings(JsonElement parent, string name, int limit, out string[] values)
    {
        values = [];
        if (!TryArray(parent, name, limit, out JsonElement items))
        {
            return false;
        }

        values = new string[items.GetArrayLength()];
        int index = 0;
        foreach (JsonElement item in items.EnumerateArray())
        {
            if (!TryText(item, out string? text))
            {
                return false;
            }
            values[index++] = text;
        }
        return true;
    }

    internal static void WriteStrings(Utf8JsonWriter writer, string name, string[] values)
    {
        writer.WriteStartArray(name);
        foreach (string value in values)
        {
            writer.WriteStringValue(value);
        }
        writer.WriteEndArray();
    }
}
