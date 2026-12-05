using System;

using Assimalign.Cohesion.Fabric.Storage.ResourceModel.Internal;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel;

/// <summary>
/// Represents a volume that workloads can mount.
/// </summary>
public sealed class VolumeResource : Resource
{
    /// <summary>
    /// Creates a volume from its name and desired state.
    /// </summary>
    /// <param name="name">The volume name.</param>
    /// <param name="spec">The desired capacity, access mode, and reclaim policy.</param>
    public VolumeResource(ResourceName name, VolumeSpec spec)
        : base(name, StorageResourceTypes.Volumes)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(spec.CapacityBytes);
        if (!Enum.IsDefined(spec.AccessMode))
        {
            throw new ArgumentOutOfRangeException(nameof(spec), spec.AccessMode, StorageErrorMessages.VolumeAccessModeInvalid);
        }
        if (!Enum.IsDefined(spec.Reclaim))
        {
            throw new ArgumentOutOfRangeException(nameof(spec), spec.Reclaim, StorageErrorMessages.VolumeReclaimInvalid);
        }

        Spec = spec;
    }

    /// <summary>
    /// Gets the desired capacity, access mode, and reclaim policy.
    /// </summary>
    public VolumeSpec Spec { get; }

    /// <summary>
    /// Gets the model ID used for a volume with the supplied name.
    /// </summary>
    public static ResourceId GetId(ResourceName name) => new(name, StorageResourceTypes.Volumes);
}
