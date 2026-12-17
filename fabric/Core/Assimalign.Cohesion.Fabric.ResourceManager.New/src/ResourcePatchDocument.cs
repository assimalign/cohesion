using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Holds property replacements for a deployed resource.
/// </summary>
public class ResourcePatchDocument
{
    private static readonly object _missingValue = new();

    /// <summary>
    /// Creates a patch from document field names and replacement values.
    /// </summary>
    /// <remarks>
    /// Field names are case-sensitive. A null value clears a nullable property. Omitted properties keep their values.
    /// </remarks>
    public ResourcePatchDocument(IReadOnlyList<KeyValuePair<string, object?>> changes) : this(changes, null)
    {
    }

    private protected ResourcePatchDocument(IReadOnlyList<KeyValuePair<string, object?>> changes, Type? propertiesType)
    {
        ArgumentNullException.ThrowIfNull(changes);
        Changes = Array.AsReadOnly<KeyValuePair<string, object?>>([.. changes]);
        PropertiesType = propertiesType;
    }

    /// <summary>
    /// Gets the replacements in document order.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, object?>> Changes { get; }

    /// <summary>
    /// Gets the declared properties contract for a typed patch, or null for a patch built from field names.
    /// </summary>
    public Type? PropertiesType { get; }

    /// <summary>
    /// Applies the patch to a detached copy of the resource and preserves its prerequisites.
    /// </summary>
    /// <param name="definition">The current resource definition.</param>
    /// <param name="options">The patch contracts registered for the resource categories.</param>
    /// <param name="scope">The scope that owns the definition.</param>
    /// <returns>A detached definition with the requested property changes.</returns>
    public ResourceDefinition Apply(ResourceDefinition definition, ResourcePatchOptions options, ResourceScope scope)
        => Apply(definition, options, scope, Changes, PropertiesType, static (_, _, value) => value);

    /// <summary>
    /// Applies serialized property values to a detached copy of the resource and preserves its prerequisites.
    /// </summary>
    /// <remarks>
    /// An empty value document indicates a missing value. An explicit JSON null can clear a nullable property.
    /// </remarks>
    public static ResourceDefinition ApplySerialized(ResourceDefinition definition, ResourcePatchOptions options, ResourceScope scope,
        IReadOnlyList<KeyValuePair<string, ReadOnlyMemory<byte>>> changes)
        => Apply(definition, options, scope, changes, null, ReadSerializedValue);

    private static ResourceDefinition Apply<T>(ResourceDefinition definition, ResourcePatchOptions options, ResourceScope scope,
        IReadOnlyList<KeyValuePair<string, T>> changes, Type? propertiesType,
        Func<ResourcePatchProperty, ResourceAddress, T, object?> read)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0)
        {
            throw new ArgumentException(ErrorMessages.ResourceChangeEmpty, nameof(changes));
        }
        var resource = definition.Resource;
        if (resource.Properties is null || !options.TryGetContract(definition.Category, out var contract))
        {
            throw PropertyNotWritable(changes[0].Key, definition.Resource.Id);
        }
        if (propertiesType is not null && propertiesType != contract.PropertiesType)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ResourcePatchContractMismatch, propertiesType.Name, resource.Id, contract.PropertiesType.Name), nameof(definition));
        }
        if (!contract.PropertiesType.IsInstanceOfType(definition.Resource.Properties))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ResourcePatchPropertiesIncompatible, resource.Id, contract.PropertiesType.Name));
        }

        var address = new ResourceAddress(scope, resource.Id);
        var copy = resource.Copy();
        var properties = copy.Properties!;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, input) in changes)
        {
            if (string.IsNullOrWhiteSpace(name) || !contract.TryGetProperty(name, out var field))
            {
                throw PropertyNotWritable(name, resource.Id);
            }
            if (!seen.Add(name))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ResourcePropertyChangeRepeated, name, resource.Id));
            }

            var value = read(field, address, input);
            if (value is null ? !field.AllowsNull : !field.ValueType.IsInstanceOfType(value))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ResourcePropertyChangeValueInvalid, name, field.ValueType.Name), nameof(changes));
            }
            field.SetValue(properties, value);
        }

        copy.RefreshProperties(address);
        return new ResourceDefinition(copy, definition.Category);
    }

    private static object? ReadSerializedValue(ResourcePatchProperty field, ResourceAddress address, ReadOnlyMemory<byte> document)
    {
        if (document.IsEmpty)
        {
            return _missingValue;
        }

        try
        {
            using var json = JsonDocument.Parse(document, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return field.ReadValue(address, json.RootElement);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or JsonException or InvalidOperationException)
        {
            throw new InvalidDataException(exception.Message, exception);
        }
    }

    private static InvalidOperationException PropertyNotWritable(string? name, ResourceId resource)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourcePropertyNotWritable, name, resource));
}
