using Assimalign.Cohesion.Fabric.Internal.Serialization;
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Assimalign.Cohesion.Fabric.Internal;

internal static class ResourceJsonConverters
{
    private static readonly ConcurrentDictionary<ResourceCategory, IResourceJsonConverter> _converters = new();

    internal static void Register(JsonConverter jsonConverter)
    {
        var converter = (IResourceJsonConverter)jsonConverter;
        var existing = _converters.GetOrAdd(converter.Category, converter);
        if (existing.GetType() != converter.GetType())
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.SerializerCategoryDuplicate, converter.Category));
        }
    }

    internal static Resource ReadResource(ref Utf8JsonReader reader, JsonSerializerOptions options, ResourceCategory? category = null)
    {
        var id = ResourceJsonFields.FindId(reader, options.AllowDuplicateProperties);
        if (category is not null && id.Category != category)
        {
            throw ResourceJsonFields.Invalid("category");
        }
        return RequireId(GetConverter(id, options).Read(ref reader, id, options), id);
    }

    internal static Resource ReadResource(JsonElement payload, JsonSerializerOptions options)
    {
        var id = ResourceJsonFields.Id(payload);
        return RequireId(payload.Deserialize(Contract(id, options)), id);
    }

    private static Resource RequireId(object? value, ResourceId id) =>
        value is Resource resource && resource.Id == id ? resource :
            throw new JsonException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelResourceMismatch, id));

    internal static JsonTypeInfo Contract(ResourceId id, JsonSerializerOptions options) =>
        GetConverter(id, options).GetTypeInfo(options);

    private static IResourceJsonConverter GetConverter(ResourceId id, JsonSerializerOptions options)
    {
        var category = id.Category;
        foreach (var item in options.Converters)
        {
            if (item is IResourceJsonConverter configured && configured.Category == category)
            {
                return configured;
            }
        }
        return _converters.TryGetValue(category, out var converter) ? converter :
            throw new JsonException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelCategoryUnknown, category, id));
    }
}
