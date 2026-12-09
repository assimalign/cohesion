using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

/// <summary>
/// Writes and reads the envelope of a resource model through a format's writer and reader. Each resource writes and
/// reads its own properties.
/// </summary>
internal static class ResourceModelEnvelope
{
    private const string applicationField = "application";
    private const string resourcesField = "resources";
    private const string idField = "id";
    private const string dependsOnField = "dependsOn";
    private const string bindingsField = "bindings";
    private const string allowStateChangeField = "allowStateChange";
    private const string metadataField = "metadata";
    private const string propertiesField = "properties";
    private const string resourceField = "resource";
    private const string orderField = "order";
    private const string ownerFirst = "ownerFirst";

    /// <summary>
    /// Writes a model.
    /// </summary>
    internal static void Write(IResourceModel model, ResourceModelWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString(applicationField, model.Application.Value);
        writer.WriteStartArray(resourcesField);
        foreach (var definition in model.Definitions)
        {
            WriteResource(RequireWritable(definition.Resource), definition.DependsOn, writer);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    internal static void WriteResource(IResource resource, ResourceModelWriter writer)
        => WriteResource(RequireWritable(resource), [], writer);

    private static Resource RequireWritable(IResource resource)
        => resource as Resource ?? throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.ModelResourceNotWritable, resource.Id));

    private static void WriteResource(Resource resource, IReadOnlyList<ResourceId> dependsOn, ResourceModelWriter writer)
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
        if (resource.Bindings.Count > 0)
        {
            writer.WriteStartArray(bindingsField);
            foreach (var binding in resource.Bindings)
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
        if (!resource.AllowStateChange)
        {
            writer.WriteBoolean(allowStateChangeField, false);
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
        resource.WriteProperties(writer);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    internal static IResource ReadResource(ApplicationId application, ResourceModelReader item, ResourceModelSerializerContext context)
    {
        var (resource, dependsOn, bindings) = ReadEntry(application, item, context);
        if (dependsOn is not null)
        {
            throw Invalid(ErrorMessages.ModelFieldInvalid, dependsOnField);
        }

        if (bindings is not null)
        {
            foreach (var binding in bindings.ReadItems())
            {
                var (target, order) = ReadBinding(resource.Id, binding);
                resource.BindDeserialized(new SerializedResourceBinding(new ResourceBindingReference(target), order));
            }
        }

        item.EnsureAllRead();
        return resource;
    }

    /// <summary>
    /// Reads a model. The reader is on the document's root value.
    /// </summary>
    internal static ResourceModel Read(ResourceModelReader root, ResourceModelSerializerContext context)
    {
        var application = ReadApplication(Required(root, applicationField));
        var items = Required(root, resourcesField);

        var entries = new List<(Resource Resource, ResourceModelReader? DependsOn, ResourceModelReader? Bindings)>();
        var byId = new Dictionary<ResourceId, Resource>();
        foreach (var item in items.ReadItems())
        {
            var entry = ReadEntry(application, item, context);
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
            foreach (var binding in bindings.ReadItems())
            {
                var (target, order) = ReadBinding(resource.Id, binding);
                var reference = byId.TryGetValue(target, out var found) ? found
                    : throw Invalid(ErrorMessages.ModelReferenceMissing, resource.Id, target);
                resource.Bind(new SerializedResourceBinding(reference, order));
            }
        }

        var definitions = new List<ResourceDefinition>(entries.Count);
        foreach (var (resource, dependsOn, _) in entries)
        {
            var dependencies = new List<ResourceId>();
            if (dependsOn is not null)
            {
                foreach (var dependency in dependsOn.ReadItems())
                {
                    var id = ReadId(dependency);
                    dependencies.Add(byId.ContainsKey(id) ? id : throw Invalid(ErrorMessages.ModelReferenceMissing, resource.Id, id));
                }
            }
            var definition = resource.CreateDefinition(dependencies);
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

    private static (Resource Resource, ResourceModelReader? DependsOn, ResourceModelReader? Bindings) ReadEntry(
        ApplicationId application, ResourceModelReader item, ResourceModelSerializerContext context)
    {
        var resourceId = ReadId(Required(item, idField));
        item.TryReadProperty(dependsOnField, out var dependsOn);
        item.TryReadProperty(bindingsField, out var bindings);
        var allowStateChange = item.ReadBoolean(allowStateChangeField, true);
        var properties = Required(item, propertiesField);
        if (!context.TryGetReader(resourceId.Category, out var reader))
        {
            throw Invalid(ErrorMessages.ModelCategoryUnknown, resourceId.Category, resourceId);
        }

        Resource resource;
        try
        {
            resource = reader(new ResourceAddress(application, resourceId), properties);
            properties.EnsureAllRead();
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ModelResourceUnreadable, resourceId, exception.Message), exception);
        }
        if (resource is null || resource.Id != resourceId)
        {
            throw Invalid(ErrorMessages.ModelResourceMismatch, resourceId);
        }

        resource.AllowStateChange = allowStateChange;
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
