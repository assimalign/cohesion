using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Assimalign.Cohesion.Fabric.Serialization.Json;

using Assimalign.Cohesion.Fabric.Internal;
using Assimalign.Cohesion.Fabric.Internal.Serialization;

/// <summary>
/// Converts one category of resources to and from JSON.
/// </summary>
public abstract class ResourceJsonConverter<TResource> : JsonConverter<TResource>, IResourceJsonConverter
    where TResource : Resource
{
    private readonly ConditionalWeakTable<JsonSerializerOptions, JsonTypeInfo<TResource>> _contracts = new();

    /// <summary>
    /// Gets the resource category handled by this converter.
    /// </summary>
    public abstract ResourceCategory Category { get; }

    /// <inheritdoc />
    public sealed override TResource? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var id = ResourceJsonFields.FindId(reader, options.AllowDuplicateProperties);
        return ReadResource(ref reader, id, options);
    }

    Resource IResourceJsonConverter.Read(ref Utf8JsonReader reader, ResourceId id, JsonSerializerOptions options) =>
        ReadResource(ref reader, id, options);

    private TResource ReadResource(ref Utf8JsonReader reader, ResourceId id, JsonSerializerOptions options)
    {
        if (id.Category != Category)
        {
            throw ResourceJsonFields.Invalid("id");
        }

        var resource = CreateResource(id.Name);
        var hasId = false;

        while (ResourceJsonFields.ReadNextProperty(ref reader) is { } field)
        {
            switch (field)
            {
                case "id":
                    if ((hasId && !options.AllowDuplicateProperties) || !reader.TrySkip())
                    {
                        throw ResourceJsonFields.Invalid(field);
                    }
                    hasId = true;
                    break;
                case "name" when reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(id.Name.Value):
                case "allowStateChange" when reader.TokenType is JsonTokenType.True or JsonTokenType.False:
                    break;
                case "properties" when reader.TokenType == JsonTokenType.StartObject:
                    var depth = reader.CurrentDepth;
                    try
                    {
                        ReadResourceProperties(ref reader, resource, options);
                    }
                    catch (JsonException exception) when (exception.Path is { Length: > 1 } path)
                    {
                        throw ResourceJsonFields.Invalid($"properties{path[1..]}", exception);
                    }
                    if (reader.TokenType != JsonTokenType.EndObject || reader.CurrentDepth != depth)
                    {
                        throw ResourceJsonFields.Invalid(field);
                    }
                    break;
                case "metadata" when reader.TokenType == JsonTokenType.StartObject:
                    while (ResourceJsonFields.ReadNextProperty(ref reader) is { } key)
                    {
                        if (string.IsNullOrWhiteSpace(key))
                        {
                            throw ResourceJsonFields.Invalid(field);
                        }
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            throw ResourceJsonFields.Invalid($"metadata.{key}");
                        }
                        if (!resource.Metadata.TryAdd(key, reader.GetString()!))
                        {
                            throw ResourceJsonFields.Invalid(field);
                        }
                    }
                    break;
                case "bindings" when reader.TokenType == JsonTokenType.StartArray:
                    while (ResourceJsonFields.ReadNext(ref reader) != JsonTokenType.EndArray)
                    {
                        resource.BindDeserialized(ReadBinding(ref reader));
                    }
                    break;
                case "dependsOn" when reader.TokenType == JsonTokenType.StartArray:
                    while (ResourceJsonFields.ReadNext(ref reader) != JsonTokenType.EndArray)
                    {
                        resource.AddDependency(ResourceJsonFields.ReadId(ref reader, field));
                    }
                    break;
                default:
                    throw ResourceJsonFields.Invalid(field);
            }
        }
        return resource;

        static ResourceBinding ReadBinding(ref Utf8JsonReader input)
        {
            if (input.TokenType != JsonTokenType.StartObject)
            {
                throw ResourceJsonFields.Invalid("resource");
            }
            ResourceId? reference = null;
            var order = ResourceBindingOrder.ReferenceFirst;
            while (ResourceJsonFields.ReadNextProperty(ref input) is { } field)
            {
                switch (field)
                {
                    case "resource":
                        reference = ResourceJsonFields.ReadId(ref input, field);
                        break;
                    case "order" when input.TokenType == JsonTokenType.String:
                        order = input.GetString() switch
                        {
                            "referenceFirst" => ResourceBindingOrder.ReferenceFirst,
                            "ownerFirst" => ResourceBindingOrder.OwnerFirst,
                            _ => throw ResourceJsonFields.Invalid(field)
                        };
                        break;
                    default:
                        throw ResourceJsonFields.Invalid(field);
                }
            }
            return new ResourceBinding(reference ?? throw ResourceJsonFields.Missing("resource"), order);
        }
    }

    /// <inheritdoc />
    public sealed override void Write(Utf8JsonWriter writer, TResource resource, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("id", resource.Id.Value);
        writer.WriteString("name", resource.Name.Value);

        if (resource.Properties is not null)
        {
            writer.WritePropertyName("properties");
            WriteResourceProperties(writer, resource, options);
        }
        if (resource.Metadata.Count > 0)
        {
            writer.WriteStartObject("metadata");
            foreach (var annotation in resource.Metadata)
            {
                writer.WriteString(annotation.Key, annotation.Value);
            }
            writer.WriteEndObject();
        }
        if (resource.Bindings.Count > 0)
        {
            writer.WriteStartArray("bindings");
            foreach (var binding in resource.Bindings)
            {
                writer.WriteStartObject();
                writer.WriteString("resource", binding.Reference.Value);
                if (binding.Order == ResourceBindingOrder.OwnerFirst)
                {
                    writer.WriteString("order", "ownerFirst");
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        if (resource.DependsOn.Count > 0)
        {
            writer.WriteStartArray("dependsOn");
            foreach (var prerequisite in resource.DependsOn)
            {
                writer.WriteStringValue(prerequisite.Value);
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    /// <summary>
    /// Reads the resource properties for a given resource.
    /// </summary>
    /// <param name="resource"></param>
    protected abstract void ReadResourceProperties(ref Utf8JsonReader reader, TResource resource, JsonSerializerOptions options);

    /// <summary>
    /// 
    /// </summary>
    /// <param name="resource"></param>
    protected abstract void WriteResourceProperties(Utf8JsonWriter writer, TResource resource, JsonSerializerOptions options);

    /// <summary>
    /// 
    /// </summary>
    /// <param name="name"></param>
    /// <returns></returns>
    protected abstract TResource CreateResource(ResourceName name);


    JsonTypeInfo IResourceJsonConverter.GetTypeInfo(JsonSerializerOptions options)
    {
        return _contracts.GetValue(options, settings => JsonMetadataServices.CreateValueInfo<TResource>(settings, this));
    }
}
