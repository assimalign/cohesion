using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Actions.ResourceManager;

/// <summary>
/// Handles resource actions for one category.
/// </summary>
public interface IResourceActionProvider
{
    /// <summary>
    /// Gets the category this provider handles.
    /// </summary>
    ResourceCategory Category { get; }

    /// <summary>
    /// Gets the actions supported by this provider.
    /// </summary>
    IReadOnlyList<ResourceActionDefinition> Actions { get; }

    /// <summary>
    /// Runs one of the provider's declared actions.
    /// </summary>
    /// <param name="context">The target resource state and action request.</param>
    /// <param name="cancellationToken">A token that cancels the action.</param>
    /// <returns>The action's output and any proposed spec changes.</returns>
    ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Prepares a detached resource with validated spec changes applied.
    /// </summary>
    /// <param name="resource">The current resource state to copy.</param>
    /// <param name="changes">The spec changes validated by ResourceManager.</param>
    /// <returns>A replacement resource with the same identity and type for ResourceManager to commit.</returns>
    /// <remarks>Construct the replacement without modifying the source resource or changing deployed state.</remarks>
    IResource ApplySpecChanges(IResource resource, IReadOnlyList<ResourceSpecChange> changes)
        => throw new NotSupportedException();
}
