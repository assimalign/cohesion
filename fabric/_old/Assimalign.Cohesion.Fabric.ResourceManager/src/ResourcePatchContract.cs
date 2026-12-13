using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Lists the properties a Resource Manager patch may replace.
/// </summary>
public abstract class ResourcePatchContract
{
    private readonly Dictionary<string, ResourcePatchProperty> _properties = new(StringComparer.Ordinal);

    private protected ResourcePatchContract([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type propertiesType)
    {
        PropertiesType = propertiesType;

        var nullability = new NullabilityInfoContext();
        foreach (var property in propertiesType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (property.GetMethod is { IsPublic: true, IsStatic: false } && property.SetMethod is { IsPublic: true, IsStatic: false }
                && property.GetIndexParameters().Length == 0)
            {
                var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
                var allowsNull = Nullable.GetUnderlyingType(property.PropertyType) is not null ||
                    !property.PropertyType.IsValueType && nullability.Create(property).WriteState == NullabilityState.Nullable;
                _properties.Add(name, new ResourcePatchProperty(name, property, allowsNull));
            }
        }
    }

    /// <summary>
    /// Gets the declared properties type for this contract.
    /// </summary>
    public Type PropertiesType { get; }

    /// <summary>
    /// Finds a writable property by its case-sensitive document field name.
    /// </summary>
    public bool TryGetProperty(string name, [NotNullWhen(true)] out ResourcePatchProperty? property)
        => _properties.TryGetValue(name, out property);
}
