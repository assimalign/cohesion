using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Holds property replacements selected from a resource's declared desired properties.
/// </summary>
/// <typeparam name="TProperties">The resource's declared properties type.</typeparam>
public sealed class ResourcePatchDocument<TProperties> : ResourcePatchDocument where TProperties : ResourceProperties
{
    /// <summary>
    /// Creates an empty typed patch.
    /// </summary>
    public ResourcePatchDocument() : this([])
    {
    }

    private ResourcePatchDocument(IReadOnlyList<KeyValuePair<string, object?>> changes) : base(changes, typeof(TProperties))
    {
    }

    /// <summary>
    /// Returns a patch with a replacement for the selected property under its camel-case document field name.
    /// </summary>
    public ResourcePatchDocument<TProperties> Replace<TValue>(Expression<Func<TProperties, TValue>> property, TValue value)
        => new([.. Changes, new(JsonNamingPolicy.CamelCase.ConvertName(GetProperty(property).Name), value)]);

    private static PropertyInfo GetProperty<TValue>(Expression<Func<TProperties, TValue>> property)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (property.Body is not MemberExpression
            {
                Expression: ParameterExpression target,
                Member: PropertyInfo { GetMethod.IsPublic: true, SetMethod.IsPublic: true } member
            } || target != property.Parameters[0] || member.PropertyType != typeof(TValue))
        {
            throw new ArgumentException(ErrorMessages.ResourcePatchSelectorInvalid, nameof(property));
        }
        return member;
    }
}
