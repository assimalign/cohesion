using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Workloads.Internal;
using Assimalign.Cohesion.Fabric.Workloads;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Workloads;

/// <summary>
/// Lets a platform implement Resource Manager operations for the workload category.
/// </summary>
public abstract class WorkloadResourceProvider : IResourceManagerProvider
{
    /// <inheritdoc />
    public ResourceCategory Category => ResourceCategory.Workload;

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource"/> is not a workload.</exception>
    public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (resource is not WorkloadResource workload)
        {
            throw new ArgumentException(
                string.Format(CultureInfo.CurrentCulture, WorkloadsErrorMessages.WorkloadResourceRequired, resource.Id),
                nameof(resource));
        }

        return PlanAsync(workload, cancellationToken);
    }

    /// <summary>
    /// Plans the deployment of the typed workload for this platform.
    /// </summary>
    /// <param name="workload">The desired workload.</param>
    /// <param name="cancellationToken">A token that cancels planning.</param>
    /// <returns>The plan for the workload.</returns>
    protected abstract Task<ResourcePlan> PlanAsync(WorkloadResource workload, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context,
        CancellationToken cancellationToken = default);

    /// <inheritdoc />
    public abstract ValueTask<bool> ReleaseAsync(ResourceOperationContext context,
        CancellationToken cancellationToken = default);
}
