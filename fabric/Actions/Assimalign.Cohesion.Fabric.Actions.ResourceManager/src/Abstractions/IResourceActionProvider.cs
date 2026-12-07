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
    /// <returns>The action's output.</returns>
    ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionContext context, CancellationToken cancellationToken = default);
}
