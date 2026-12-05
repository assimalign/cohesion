using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A typed resource and its apply prerequisites.
/// </summary>
public sealed class ResourceModelEntry : IResourceModelEntry
{
    public ResourceModelEntry(IResource resource, IReadOnlyList<ResourceId> dependsOn)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(dependsOn);
        Resource = resource;
        DependsOn = Array.AsReadOnly<ResourceId>([.. dependsOn]);
    }

    public IResource Resource { get; }
    public IReadOnlyList<ResourceId> DependsOn { get; }
}
