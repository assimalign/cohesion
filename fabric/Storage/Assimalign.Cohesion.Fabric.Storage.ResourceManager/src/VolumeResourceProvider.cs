using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager;
using Assimalign.Cohesion.Fabric.Storage.ResourceManager.Internal;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceManager;

/// <summary>
/// Adapts a platform's volume implementation to the Fabric ResourceManager contract.
/// </summary>
public abstract class VolumeResourceProvider : IResourceManagerProvider
{
    /// <inheritdoc />
    public ResourceCategory Category => StorageResourceTypes.Volumes;

    Task<ResourcePlan> IResourceManagerProvider.PlanAsync(IResource resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (resource is not VolumeResource volume)
        {
            throw new ArgumentException(StorageProviderErrorMessages.VolumeResourceRequired, nameof(resource));
        }

        return PlanAsync(volume, cancellationToken);
    }

    /// <summary>
    /// Plans the platform operations needed for the volume.
    /// </summary>
    protected abstract Task<ResourcePlan> PlanAsync(VolumeResource volume, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);

    /// <inheritdoc />
    public abstract ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);
}
