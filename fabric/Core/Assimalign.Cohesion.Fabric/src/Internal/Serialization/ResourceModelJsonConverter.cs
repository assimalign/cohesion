using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Internal;

using Assimalign.Cohesion.Fabric.Internal.Serialization;

internal sealed class ResourceModelJsonConverter : JsonConverter<ResourceModel>
{
    public override ResourceModel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw ResourceJsonFields.Invalid("scope");
        }

        ResourceScope? scope = null;
        ResourceScope? legacyApplication = null;
        string? collectionName = null;
        List<ResourceDefinition>? definitions = null;
        while (ResourceJsonFields.ReadNextProperty(ref reader) is { } field)
        {
            switch (field)
            {
                case "scope" when reader.TokenType == JsonTokenType.String &&
                    (scope is null || options.AllowDuplicateProperties):
                    scope = ReadScope(ref reader, field);
                    break;
                case "application" when reader.TokenType == JsonTokenType.String &&
                    (legacyApplication is null || options.AllowDuplicateProperties):
                    legacyApplication = ReadScope(ref reader, field);
                    break;
                case "definitions" or "resources" when reader.TokenType == JsonTokenType.StartArray:
                    if (collectionName is not null && (field != collectionName || !options.AllowDuplicateProperties))
                    {
                        throw ResourceJsonFields.Invalid(field);
                    }
                    collectionName = field;
                    definitions = [];
                    while (ResourceJsonFields.ReadNext(ref reader) != JsonTokenType.EndArray)
                    {
                        // Earlier manifests place bare resource objects in the resources array.
                        var resource = field == "resources"
                            ? ResourceJsonConverters.ReadResource(ref reader, options)
                            : ReadDefinition(ref reader, options);
                        definitions.Add(new ResourceDefinition(resource, resource.Id.Category));
                    }
                    break;
                default:
                    throw ResourceJsonFields.Invalid(field);
            }
        }

        if (scope.HasValue && legacyApplication.HasValue && scope.Value.GetPath() != legacyApplication.Value.GetPath())
        {
            throw ResourceJsonFields.Invalid("scope");
        }
        return CreateModel(
            scope ?? legacyApplication ?? throw ResourceJsonFields.Missing("scope"),
            definitions ?? throw ResourceJsonFields.Missing("definitions"));
    }

    public override void Write(Utf8JsonWriter writer, ResourceModel value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("scope", value.Scope.GetPath());
        writer.WriteStartArray("definitions");
        foreach (var entry in value.Definitions)
        {
            if (entry.Category != entry.Resource.Id.Category)
            {
                throw ResourceJsonFields.Invalid("category");
            }
            writer.WriteStartObject();
            writer.WriteString("category", entry.Category.Value);
            writer.WritePropertyName("resource");
            JsonSerializer.Serialize(writer, entry.Resource, ResourceJsonConverters.Contract(entry.Resource.Id, options));
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static ResourceScope ReadScope(ref Utf8JsonReader reader, string field)
    {
        try
        {
            var context = ResourceModelJsonContext.Default;
            if (field == "application" || reader.GetString()!.Contains("/applications/", StringComparison.Ordinal))
            {
                return JsonSerializer.Deserialize(ref reader, context.ApplicationId);
            }
            return JsonSerializer.Deserialize(ref reader, context.TenantId);
        }
        catch (JsonException exception)
        {
            throw ResourceJsonFields.Invalid(field, exception);
        }
    }

    private static Resource ReadDefinition(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw ResourceJsonFields.Invalid("category");
        }

        ResourceCategory? category = null;
        Resource? resource = null;
        List<List<ResourceId>>? dependencyLists = null;
        Utf8JsonReader payload = default;
        while (ResourceJsonFields.ReadNextProperty(ref reader) is { } field)
        {
            switch (field)
            {
                case "category" when reader.TokenType == JsonTokenType.String &&
                    (category is null || options.AllowDuplicateProperties):
                    category = JsonSerializer.Deserialize(ref reader, ResourceModelJsonContext.Default.ResourceCategory)
                        ?? throw ResourceJsonFields.Invalid(field);
                    break;
                case "resource" when reader.TokenType == JsonTokenType.StartObject &&
                    (payload.TokenType == JsonTokenType.None || options.AllowDuplicateProperties):
                    payload = reader;
                    if (category is not null && !options.AllowDuplicateProperties)
                    {
                        resource = ResourceJsonConverters.ReadResource(ref reader, options, category);
                    }
                    else if (!reader.TrySkip())
                    {
                        throw ResourceJsonFields.Invalid(field);
                    }
                    break;
                case "dependsOn" when dependencyLists is null || options.AllowDuplicateProperties:
                    (dependencyLists ??= []).Add(ResourceJsonFields.ReadDependencies(ref reader));
                    break;
                default:
                    throw ResourceJsonFields.Invalid(field);
            }
        }

        if (category is null)
        {
            throw ResourceJsonFields.Missing("category");
        }
        if (payload.TokenType == JsonTokenType.None)
        {
            throw ResourceJsonFields.Missing("resource");
        }

        // A late or repeated category selects the converter after the definition closes.
        var resourceReader = payload;
        resource ??= ResourceJsonConverters.ReadResource(ref resourceReader, options, category);
        if (dependencyLists is not null)
        {
            // Bindings can add dependencies to the resource. Compare only the explicit lists from the JSON.
            var inner = ResourceJsonFields.TryFindProperty(ref payload, "dependsOn"u8, options.AllowDuplicateProperties)
                ? ResourceJsonFields.ReadDependencies(ref payload).ToHashSet()
                : null;
            foreach (var dependencies in dependencyLists)
            {
                if (inner is not null && !inner.SetEquals(dependencies))
                {
                    throw ResourceJsonFields.Invalid("dependsOn");
                }
                foreach (var dependency in dependencies)
                {
                    resource.AddDependency(dependency);
                }
            }
        }
        return resource;
    }

    private static ResourceModel CreateModel(ResourceScope scope, List<ResourceDefinition> definitions)
    {
        var resources = new Dictionary<ResourceId, Resource>(definitions.Count);
        foreach (var definition in definitions)
        {
            var resource = definition.Resource;
            if (!resources.TryAdd(resource.Id, resource))
            {
                throw new JsonException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelResourceDuplicate, resource.Id));
            }
            resource.RefreshProperties(new ResourceAddress(scope, resource.Id));
        }

        foreach (var resource in resources.Values)
        {
            foreach (var binding in resource.Bindings)
            {
                if (!resources.TryGetValue(binding.Reference, out var target))
                {
                    throw MissingReference(resource.Id, binding.Reference);
                }
                binding.Resolve(target);
                if (binding.Order == ResourceBindingOrder.OwnerFirst)
                {
                    target.AddDependency(resource.Id);
                }
            }
            foreach (var dependency in resource.DependsOn)
            {
                if (!resources.ContainsKey(dependency))
                {
                    throw MissingReference(resource.Id, dependency);
                }
            }
        }
        return new ResourceModel(scope, definitions);
    }

    private static JsonException MissingReference(ResourceId owner, ResourceId target) =>
        new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelReferenceMissing, owner, target));
}
