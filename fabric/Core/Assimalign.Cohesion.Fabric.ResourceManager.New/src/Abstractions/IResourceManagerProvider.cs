using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

using Provider;

/// <summary>
/// Plans, reconciles and releases resources in one category.
/// </summary>
public interface IResourceManagerProvider
{
    /// <summary>
    /// Gets the category this provider operates.
    /// </summary>
    ResourceCategory Category { get; }

    /// <summary>
    /// Plans the steps needed for the desired resource.
    /// </summary>
    /// <param name="resource">The typed resource from the application manifest.</param>
    /// <param name="cancellationToken">A token that cancels planning.</param>
    /// <returns>The plan for the resource.</returns>
    Task<ProviderResourcePlan> PlanAsync(Resource resource, CancellationToken cancellationToken = default);

    /// <summary>
    /// Converges the platform toward the resource's spec and reports what it observed.
    /// </summary>
    /// <param name="context">What the reconcile observes.</param>
    /// <param name="cancellationToken">A token that cancels the reconcile.</param>
    /// <returns>The observation.</returns>
    ValueTask<ProviderResourceReconcileResult> ReconcileAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases what the resource owns before it is deleted.
    /// </summary>
    /// <param name="context">What the release observes.</param>
    /// <param name="cancellationToken">A token that cancels the release.</param>
    /// <returns>Whether the resource is released.</returns>
    /// <remarks>
    /// Report success when the resource is already gone. The manager retries releases after a
    /// cancelled delete or a failed cleanup.
    /// </remarks>
    ValueTask<bool> ReleaseAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default);
}
