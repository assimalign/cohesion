using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A typed resource and its apply prerequisites.
/// </summary>
/// <typeparam name="TResource">The type of the resource.</typeparam>
public abstract class ResourceDefinition<TResource> : ResourceDefinition  where TResource : Resource
{
    /// <summary>
    /// Creates a definition for a resource and the resources it must be applied after.
    /// </summary>
    /// <param name="resource">The resource's desired state.</param>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> or <paramref name="dependsOn"/> is <see langword="null"/>.</exception>
    public ResourceDefinition(TResource resource, ResourceCategory category, IReadOnlyList<ResourceId> dependsOn) 
        : base(resource, category, dependsOn)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(dependsOn);
        Resource = resource;
    }

    /// <summary>
    /// Gets the resource's desired state, as its own type.
    /// </summary>
    public new TResource Resource { get; }
}
