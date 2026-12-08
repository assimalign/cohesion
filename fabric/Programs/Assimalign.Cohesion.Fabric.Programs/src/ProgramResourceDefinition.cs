using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The base definition of a project-backed resource.
/// </summary>
/// <typeparam name="TResource">The type of the defined resource.</typeparam>
/// <typeparam name="TProperties">The type of the resource's properties.</typeparam>
public abstract class ProgramResourceDefinition<TResource, TProperties> : ResourceDefinition<TResource>
    where TProperties : ProgramResourceProperties
    where TResource : ProgramResource<TProperties>
{
    /// <summary>
    /// Creates a definition for a project-backed resource and the resources it must be applied after.
    /// </summary>
    /// <param name="resource">The resource's desired state.</param>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> or <paramref name="dependsOn"/> is <see langword="null"/>.</exception>
    protected ProgramResourceDefinition(
        TResource resource, 
        IReadOnlyList<ResourceId> dependsOn) 
        : base(resource, dependsOn)
    {
    }
}
