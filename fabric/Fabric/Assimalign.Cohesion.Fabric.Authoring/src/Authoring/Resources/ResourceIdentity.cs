using System.Collections.Generic;
using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies a resource within the application model.
/// </summary>
public sealed class ResourceIdentity
{
    private readonly Dictionary<string, string> _tags = new();

    /// <summary>Creates the identity used by a declaration or external reference.</summary>
    /// <param name="owner">The builder that owns the identity.</param>
    /// <param name="application">The name of an external application, if any.</param>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="name">The resource name.</param>
    /// <param name="onlyOn">The sole platform of a platform-specific resource, if any.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ResourceIdentity(
        IFabricApplicationBuilder owner,
        string? application,
        ResourceTypeName type,
        ResourceName name,
        Platform? onlyOn)
    {
        Owner = owner;
        Application = application;
        Type = type;
        Name = name;
        OnlyOn = onlyOn;
    }

    internal IFabricApplicationBuilder Owner { get; }
    /// <summary>
    /// Gets the owning application name for an external resource.
    /// </summary>
    public string? Application { get; }
    /// <summary>
    /// Gets the resource type identifier.
    /// </summary>
    public ResourceTypeName Type { get; }
    /// <summary>
    /// Gets the resource name.
    /// </summary>
    public ResourceName Name { get; }
    /// <summary>
    /// Gets the sole platform of a platform-specific resource, if any.
    /// </summary>
    public Platform? OnlyOn { get; }
    internal bool IsFabric { get; set; }
    /// <summary>Gets the effective ports recorded when declaring a program.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public IReadOnlyList<ResourcePort>? Ports { get; internal set; }
    /// <summary>
    /// Gets the effective scale reported for the program, if any.
    /// </summary>
    /// <remarks>For platform packages validating settings against a workload’s instance range.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Scale? Scale { get; internal set; }

    /// <summary>
    /// Reads a value attached to the resource identity by its provider.
    /// </summary>
    /// <param name="key">The key for the entry.</param>
    /// <returns>The associated tag value, or null when no tag exists.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string? Tag(string key) => _tags.GetValueOrDefault(key);

    internal void SetTag(string key, string value) => _tags[key] = value;

    /// <inheritdoc />
public override string ToString() => Application is null ? $"{Type}/{Name}" : $"{Application}/{Type}/{Name}";
}
