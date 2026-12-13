using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.Internal;

using Assimalign.Cohesion.Fabric.Internal.Serialization;

internal static class ResourceJsonFields
{
    internal static JsonException Invalid(string field, Exception? cause = null) =>
        new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelFieldInvalid, field), cause);

    internal static JsonException Missing(string field) =>
        new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelFieldMissing, field));

    internal static JsonTokenType ReadNext(ref Utf8JsonReader reader) =>
        reader.Read() ? reader.TokenType : throw new JsonException();

    // Leave the reader on the property's value or the object's closing token.
    internal static string? ReadNextProperty(ref Utf8JsonReader reader)
    {
        if (ReadNext(ref reader) == JsonTokenType.EndObject)
        {
            return null;
        }
        if (reader.TokenType != JsonTokenType.PropertyName)
        {
            throw new JsonException();
        }
        var name = reader.GetString()!;
        ReadNext(ref reader);
        return name;
    }

    internal static ResourceId ReadId(ref Utf8JsonReader reader, string field) =>
        reader.TokenType == JsonTokenType.String
            ? JsonSerializer.Deserialize(ref reader, ResourceModelJsonContext.Default.ResourceId)
            : throw Invalid(field);

    // Take a copy so the selected converter still starts on the resource's opening token.
    internal static ResourceId FindId(Utf8JsonReader reader, bool allowDuplicateProperties)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw Invalid("id");
        }
        return TryFindProperty(ref reader, "id"u8, allowDuplicateProperties)
            ? ReadId(ref reader, "id")
            : throw Missing("id");
    }

    internal static bool TryFindProperty(ref Utf8JsonReader reader, ReadOnlySpan<byte> name, bool allowDuplicateProperties)
    {
        var scan = reader;
        var found = false;
        while (ReadNext(ref scan) == JsonTokenType.PropertyName)
        {
            var matches = scan.ValueTextEquals(name);
            ReadNext(ref scan);
            if (matches)
            {
                reader = scan;
                if (!allowDuplicateProperties)
                {
                    return true;
                }
                found = true;
            }
            if (!scan.TrySkip())
            {
                throw new JsonException();
            }
        }
        return found;
    }

    internal static List<ResourceId> ReadDependencies(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw Invalid("dependsOn");
        }
        var dependencies = new List<ResourceId>();
        while (ReadNext(ref reader) != JsonTokenType.EndArray)
        {
            dependencies.Add(ReadId(ref reader, "dependsOn"));
        }
        return dependencies;
    }

    internal static void RequireKind(JsonElement value, JsonValueKind kind, string field)
    {
        if (value.ValueKind != kind)
        {
            throw Invalid(field);
        }
    }

    internal static JsonElement Required(JsonElement element, string name)
    {
        RequireKind(element, JsonValueKind.Object, name);
        return element.TryGetProperty(name, out var value) ? value :
            throw Missing(name);
    }

    internal static string String(JsonElement value, string name)
    {
        RequireKind(value, JsonValueKind.String, name);
        return value.GetString()!;
    }

    internal static ResourceId Id(JsonElement resource) => ReadId(Required(resource, "id"), "id");

    private static ResourceId ReadId(JsonElement value, string field)
    {
        RequireKind(value, JsonValueKind.String, field);
        return value.Deserialize(ResourceModelJsonContext.Default.ResourceId);
    }
}
