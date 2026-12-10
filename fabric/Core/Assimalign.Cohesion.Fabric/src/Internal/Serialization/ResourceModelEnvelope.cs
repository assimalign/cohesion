using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

/// <summary>
/// Writes and reads the envelope of a resource model through its format's writer and reader.
/// </summary>
internal static class ResourceModelEnvelope
{
    private const string applicationField = "application";
    private const string resourcesField = "resources";
    private const string idField = "id";
    private const string dependsOnField = "dependsOn";
    private const string bindingsField = "bindings";
    private const string legacyAllowStateChangeField = "allowStateChange";
    private const string metadataField = "metadata";
    private const string propertiesField = "properties";
    private const string resourceField = "resource";
    private const string orderField = "order";
    private const string ownerFirst = "ownerFirst";

    /// <summary>
    /// Writes a model.
    /// </summary>
    internal static void Write(IResourceModel model, ResourceModelWriter writer, ResourceModelSerializerReaderContext options)
    {
        writer.WriteStartObject();
        writer.WriteString(applicationField, model.Application.Value);
        writer.WriteStartArray(resourcesField);
        foreach (var definition in model.Definitions)
        {
            WriteResource(definition.Resource, definition.DependsOn, writer, options);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    internal static void WriteResource(IResource resource, ResourceModelWriter writer, ResourceModelSerializerReaderContext options)
        => WriteResource(resource, [], writer, options);

    private static void WriteResource(IResource resource, IReadOnlyList<ResourceId> dependsOn, ResourceModelWriter writer,
        ResourceModelSerializerReaderContext options)
    {
        writer.WriteStartObject();
        writer.WriteString(idField, resource.Id.Value);
        if (dependsOn.Count > 0)
        {
            writer.WriteStartArray(dependsOnField);
            foreach (var dependency in dependsOn)
            {
                writer.WriteString(dependency.Value);
            }
            writer.WriteEndArray();
        }
        if (resource is IBindableResource { Bindings.Count: > 0 } bindable)
        {
            writer.WriteStartArray(bindingsField);
            foreach (var binding in bindable.Bindings)
            {
                writer.WriteStartObject();
                writer.WriteString(resourceField, binding.Reference.Id.Value);
                switch (binding.Order)
                {
                    case ResourceBindingOrder.ReferenceFirst:
                        break;
                    case ResourceBindingOrder.OwnerFirst:
                        writer.WriteString(orderField, ownerFirst);
                        break;
                    default:
                        throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                            ErrorMessages.BindingDeploymentOrderInvalid, binding.GetType().Name, resource.Id));
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        if (resource.Metadata.Count > 0)
        {
            writer.WriteStartObject(metadataField);
            foreach (var (key, value) in resource.Metadata)
            {
                if (key.Length == 0)
                {
                    throw Invalid(ErrorMessages.ModelMetadataKeyEmpty, metadataField);
                }
                if (value is null)
                {
                    throw Invalid(ErrorMessages.ModelFieldInvalid, metadataField + "." + key);
                }
                writer.WriteString(key, value);
            }
            writer.WriteEndObject();
        }

        writer.WriteStartObject(propertiesField);
        if (!options.TryGetConverter(resource.Category, out var converter))
        {
            throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelResourceNotWritable, resource.Id));
        }
        converter.Write(resource, writer);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    internal static IResource ReadResource(ApplicationId application, ResourceModelReader item, ResourceModelSerializerReaderContext options)
    {
        var (resource, dependsOn, bindings) = ReadEntry(application, item, options);
        if (dependsOn is not null)
        {
            throw Invalid(ErrorMessages.ModelFieldInvalid, dependsOnField);
        }

        if (bindings is not null)
        {
            foreach (var binding in bindings.ReadArray())
            {
                var (target, order) = ReadBinding(resource.Id, binding);
                AddBinding(resource, new SerializedResourceBinding(new ResourceBindingReference(target), order), detached: true);
            }
        }

        item.EnsureAllRead();
        return resource;
    }

    /// <summary>
    /// Reads a model. The reader is on the document's root value.
    /// </summary>
    internal static ResourceModel Read(ResourceModelReader root, ResourceModelSerializerReaderContext options)
    {
        var application = ReadApplication(Required(root, applicationField));
        var items = Required(root, resourcesField);

        var entries = new List<(IResource Resource, ResourceModelReader? DependsOn, ResourceModelReader? Bindings)>();
        var byId = new Dictionary<ResourceId, IResource>();
        foreach (var item in items.ReadArray())
        {
            var entry = ReadEntry(application, item, options);
            if (!byId.TryAdd(entry.Resource.Id, entry.Resource))
            {
                throw Invalid(ErrorMessages.ModelResourceDuplicate, entry.Resource.Id);
            }
            entries.Add(entry);
        }

        foreach (var (resource, _, bindings) in entries)
        {
            if (bindings is null)
            {
                continue;
            }
            foreach (var binding in bindings.ReadArray())
            {
                var (target, order) = ReadBinding(resource.Id, binding);
                var reference = byId.TryGetValue(target, out var found) ? found
                    : throw Invalid(ErrorMessages.ModelReferenceMissing, resource.Id, target);
                AddBinding(resource, new SerializedResourceBinding(reference, order), detached: false);
            }
        }

        var definitions = new List<ResourceDefinition>(entries.Count);
        foreach (var (resource, dependsOn, _) in entries)
        {
            var dependencies = new List<ResourceId>();
            if (dependsOn is not null)
            {
                foreach (var dependency in dependsOn.ReadArray())
                {
                    var id = ReadId(dependency);
                    dependencies.Add(byId.ContainsKey(id) ? id : throw Invalid(ErrorMessages.ModelReferenceMissing, resource.Id, id));
                }
            }
            var definition = resource is Resource typed ? typed.Define(dependencies) : new ResourceDefinition(resource, dependencies);
            if (definition is null || !ReferenceEquals(definition.Resource, resource))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ResourceDefinitionInvalid, resource.Id));
            }
            definitions.Add(definition);
        }

        root.EnsureAllRead();
        return new ResourceModel(application, definitions);
    }

    private static (IResource Resource, ResourceModelReader? DependsOn, ResourceModelReader? Bindings) ReadEntry(
        ApplicationId application, ResourceModelReader item, ResourceModelSerializerReaderContext options)
    {
        var resourceId = ReadId(Required(item, idField));
        item.TryReadProperty(dependsOnField, out var dependsOn);
        item.TryReadProperty(bindingsField, out var bindings);
        _ = item.ReadBoolean(legacyAllowStateChangeField, true);
        var properties = Required(item, propertiesField);
        if (!options.TryGetConverter(resourceId.Category, out var converter))
        {
            throw Invalid(ErrorMessages.ModelCategoryUnknown, resourceId.Category, resourceId);
        }

        var address = new ResourceAddress(application, resourceId);
        IResource resource;
        try
        {
            resource = converter.Read(address, properties);
            if (resource is null || resource.Id != resourceId)
            {
                throw Invalid(ErrorMessages.ModelResourceMismatch, resourceId);
            }
            properties.EnsureAllRead();
            if (resource is Resource typed)
            {
                typed.RefreshProperties(address);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ModelResourceUnreadable, resourceId, exception.Message), exception);
        }
        if (item.TryReadProperty(metadataField, out var metadata))
        {
            foreach (var (key, value) in metadata.ReadProperties())
            {
                if (key.Length == 0)
                {
                    throw Invalid(ErrorMessages.ModelMetadataKeyEmpty, metadataField);
                }
                resource.Metadata[key] = value.ReadString();
            }
        }
        return (resource, dependsOn, bindings);
    }

    private static void AddBinding(IResource resource, SerializedResourceBinding binding, bool detached)
    {
        if (detached && resource is Resource typed)
        {
            typed.BindDeserialized(binding);
            return;
        }
        if (resource is not IBindableResource bindable)
        {
            throw Invalid(ErrorMessages.ModelFieldInvalid, bindingsField);
        }
        bindable.Bind(binding);
    }

    private static (ResourceId Target, ResourceBindingOrder Order) ReadBinding(ResourceId owner, ResourceModelReader binding)
    {
        var target = binding.TryReadProperty(resourceField, out var value) ? ReadId(value)
            : throw Invalid(ErrorMessages.ModelBindingTargetMissing, owner);
        var order = binding.ReadString(orderField) switch
        {
            null => ResourceBindingOrder.ReferenceFirst,
            ownerFirst => ResourceBindingOrder.OwnerFirst,
            _ => throw Invalid(ErrorMessages.ModelFieldInvalid, orderField),
        };
        return (target, order);
    }

    private static ResourceModelReader Required(ResourceModelReader reader, string field)
        => reader.TryReadProperty(field, out var value) ? value : throw Invalid(ErrorMessages.ModelFieldMissing, field);

    private static ApplicationId ReadApplication(ResourceModelReader value)
    {
        var text = value.ReadString();
        var parts = text.Split('/');
        if (parts.Length != 4 || parts[0] != "tenants" || parts[2] != "applications")
        {
            throw Invalid(ErrorMessages.ApplicationIdInvalid, text);
        }
        try
        {
            return new ApplicationId(new TenantId(parts[1]), parts[3]);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(exception.Message, exception);
        }
    }

    private static ResourceId ReadId(ResourceModelReader value)
    {
        var text = value.ReadString();
        try
        {
            return text;
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(exception.Message, exception);
        }
    }

    private static InvalidDataException Invalid(string format, params object?[] arguments)
        => new(string.Format(CultureInfo.CurrentCulture, format, arguments));
}
