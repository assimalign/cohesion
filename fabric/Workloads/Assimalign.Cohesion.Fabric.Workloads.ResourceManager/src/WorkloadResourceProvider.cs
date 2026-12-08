using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager;

namespace Assimalign.Cohesion.Fabric.Workloads.ResourceManager;

/// <summary>
/// Lets a platform implement Resource Manager operations for the workload category.
/// </summary>
public abstract class WorkloadResourceProvider : IResourceManagerProvider
{
    /// <inheritdoc />
    public ResourceCategory Category => WorkloadResourceTypes.Workloads;

    /// <inheritdoc />
    public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (resource is not WorkloadResource workload)
        {
            throw new ArgumentException($"Resource '{resource.Id}' must be a {nameof(WorkloadResource)}.", nameof(resource));
        }

        return PlanAsync(workload, cancellationToken);
    }

    /// <summary>
    /// Plans the deployment of the typed workload for this platform.
    /// </summary>
    protected abstract Task<ResourcePlan> PlanAsync(WorkloadResource workload, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context,
        CancellationToken cancellationToken = default);

    /// <inheritdoc />
    public abstract ValueTask<bool> ReleaseAsync(ResourceOperationContext context,
        CancellationToken cancellationToken = default);
}
