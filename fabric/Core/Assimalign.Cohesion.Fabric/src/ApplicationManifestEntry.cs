using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>A typed resource and its apply prerequisites in an application manifest.</summary>
public sealed class ApplicationManifestEntry
{
    /// <summary>Creates a resource entry with its prerequisites.</summary>
    /// <param name="resource">The resource's desired state.</param>
    /// <param name="requires">The IDs of resources in this manifest that must be applied first.</param>
    public ApplicationManifestEntry(IResource resource, IReadOnlyList<ResourceId> requires)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(requires);
        Resource = resource;
        Requires = Array.AsReadOnly<ResourceId>([.. requires]);
    }

    /// <summary>Gets the resource's desired state.</summary>
    public IResource Resource { get; }

    /// <summary>Gets the IDs of resources in this manifest that must be applied first.</summary>
    public IReadOnlyList<ResourceId> Requires { get; }
}
