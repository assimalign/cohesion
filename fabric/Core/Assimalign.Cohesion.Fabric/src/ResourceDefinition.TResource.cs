using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A typed resource and its apply prerequisites.
/// </summary>
public abstract class ResourceDefinition<TResource> : ResourceDefinition 
    where TResource : Resource
{
    public ResourceDefinition(TResource resource, IReadOnlyList<ResourceId> dependsOn) : base(resource, dependsOn)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(dependsOn);
        Resource = resource;
    }
    public new TResource Resource { get; }
}
