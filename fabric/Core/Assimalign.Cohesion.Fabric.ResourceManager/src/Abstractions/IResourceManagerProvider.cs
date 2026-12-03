using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>Plans and operates the resources of one category.</summary>
public interface IResourceManagerProvider
{
    /// <summary>Gets the category this provider operates.</summary>
    ResourceCategory Category { get; }

    /// <summary>Plans the steps needed for the desired resource.</summary>
    /// <param name="resource">The typed resource from the application manifest.</param>
    /// <param name="cancellationToken">A token that cancels planning.</param>
    /// <returns>The plan for the resource.</returns>
    Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default);

    /// <summary>
    /// Converges the platform toward the resource's spec and reports what it observed.
    /// </summary>
    /// <param name="context">What the reconcile observes.</param>
    /// <param name="cancellationToken">A token that cancels the reconcile.</param>
    /// <returns>The observation.</returns>
    ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases what the resource owns before it is deleted.
    /// </summary>
    /// <param name="context">What the release observes.</param>
    /// <param name="cancellationToken">A token that cancels the release.</param>
    /// <returns>Whether the resource is released.</returns>
    ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs one of the provider's declared actions.
    /// </summary>
    /// <param name="context">The resource operation context.</param>
    /// <param name="action">The name of the action.</param>
    /// <param name="cancellationToken">A token that cancels the action.</param>
    /// <returns>A task that completes when the action has run.</returns>
    ValueTask InvokeActionAsync(ResourceOperationContext context, string action, CancellationToken cancellationToken = default);
}
