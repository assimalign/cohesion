using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies an area and resource type.
/// </summary>
public partial class ResourceCategory
{
    private ResourceCategory(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var separator = value.IndexOf('/');
        if (separator <= 0 || separator == value.Length - 1 || value.IndexOf('/', separator + 1) >= 0 ||
            value.AsSpan().ContainsAny(" \t\r\n"))
        {
            throw new FormatException("A resource category must have the form namespace/type.");
        }

        Value = value;
        Namespace = value[..separator];
        Type = value[(separator + 1)..];
    }

    /// <summary>
    /// Creates a resource category from its namespace and type.
    /// </summary>
    /// <param name="ns">The namespace that owns the type.</param>
    /// <param name="type">The name of the resource type.</param>
    public ResourceCategory(string ns, string type)
        : this(string.Join('/', ns, type))
    {
    }

    /// <summary>
    /// Gets the namespace that owns the type.
    /// </summary>
    public string Namespace { get; }

    /// <summary>
    /// Gets the name of the resource type.
    /// </summary>
    public string Type { get; }
}
