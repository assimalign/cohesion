using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A resource and its apply prerequisites.
/// </summary>
public class ResourceDefinition
{
    /// <summary>
    /// Creates a definition for a resource and the resources it must be applied after.
    /// </summary>
    public ResourceDefinition(Resource resource, ResourceCategory category)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(category);
        Resource = resource;
        Category = category;
    }

    /// <summary>
    ///  Gets the resource's desired state.
    /// </summary>
    public Resource Resource { get; }

    /// <summary>
    /// Gets the category of the resource.
    /// </summary>
    public ResourceCategory Category { get; }
}