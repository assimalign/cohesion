using System;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a resource within its application by category and name.
/// </summary>
/// <remarks>
/// <para>The string form is:</para>
/// <code>
/// {namespace}/{type}/{name}
/// </code>
/// <para>
/// The first two parts are the <see cref="ResourceCategory"/> and the third is the
/// <see cref="ResourceName"/>. The namespace <c>tenants</c> is reserved for <see cref="TenantId"/>
/// and <see cref="ApplicationId"/>. A resource ID carries no tenant or application; a
/// <see cref="ResourceAddress"/> pairs it with its application.
/// </para>
/// </remarks>
public partial struct ResourceId
{
    private const string reservedNamespace = "tenants";

    private ResourceId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var parts = value.Split('/');
        if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]) || !NameRule.IsValid(parts[2]))
        {
            throw new FormatException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourceIdInvalid, value));
        }

        ThrowIfReserved(new ResourceCategory(parts[0], parts[1]));
        Value = value;
    }

    /// <summary>
    /// Creates a resource ID from a resource name and category.
    /// </summary>
    /// <param name="name">The resource name.</param>
    /// <param name="category">The resource category.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> has no value.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="category"/> is null.</exception>
    /// <exception cref="FormatException">The category's namespace is <c>tenants</c>.</exception>
    public ResourceId(ResourceName name, ResourceCategory category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        ArgumentNullException.ThrowIfNull(category);
        ThrowIfReserved(category);
        Value = $"{category.Value}/{name.Value}";
    }

    /// <summary>
    /// Gets the resource category, or null for a default resource ID.
    /// </summary>
    public ResourceCategory Category => Value is null ? null! : new ResourceCategory(Value.Split('/')[0], Value.Split('/')[1]);

    /// <summary>
    /// Gets the resource name. A default resource ID has a default name.
    /// </summary>
    public ResourceName Name => Value is null ? default : new ResourceName(Value[(Value.LastIndexOf('/') + 1)..]);

    private static void ThrowIfReserved(ResourceCategory category)
    {
        if (string.Equals(category.Namespace, reservedNamespace, StringComparison.Ordinal))
        {
            throw new FormatException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourceNamespaceReserved, category.Value));
        }
    }
}
