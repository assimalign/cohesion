using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Storage.Internal;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Storage;

/// <summary>
/// Adapts a platform's volume implementation to the Fabric ResourceManager contract.
/// </summary>
public abstract class VolumeResourceProvider : IResourceManagerProvider
{
    /// <inheritdoc />
    public ResourceCategory Category => ResourceCategory.StorageVolume;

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
    /// <param name="volume">The desired volume.</param>
    /// <param name="cancellationToken">A token that cancels planning.</param>
    /// <returns>The plan for the volume.</returns>
    protected abstract Task<ResourcePlan> PlanAsync(VolumeResource volume, CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);

    /// <inheritdoc />
    public abstract ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);
}
