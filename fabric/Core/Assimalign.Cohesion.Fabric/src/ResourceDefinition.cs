using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A resource and its apply prerequisites.
/// </summary>
public abstract class ResourceDefinition
{
    /// <summary>
    /// Creates a definition for a resource and the resources it must be applied after.
    /// </summary>
    public ResourceDefinition(Resource resource, ResourceCategory category, IReadOnlyList<ResourceId> dependsOn)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(category);
        ArgumentNullException.ThrowIfNull(dependsOn);
        Resource = resource;
        Category = category;
        DependsOn = Array.AsReadOnly<ResourceId>([.. dependsOn]);
    }

    /// <summary>
    ///  Gets the resource's desired state.
    /// </summary>
    public Resource Resource { get; }

    /// <summary>
    /// Gets the category of the resource.
    /// </summary>
    public ResourceCategory Category { get; }

    /// <summary>
    /// Gets the IDs of resources in this manifest that must be applied first.
    /// </summary>
    public virtual IReadOnlyList<ResourceId> DependsOn { get; }

    /// <summary>
    /// Validates the definition. A plain definition completes without diagnostics.
    /// </summary>
    /// <param name="context">The validation context.</param>
    /// <param name="cancellationToken">A token that cancels validation.</param>
    /// <returns>A task that completes when validation finishes.</returns>
    public virtual ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        return ValueTask.CompletedTask;
    }
}
