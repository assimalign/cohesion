using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares the capacity, access mode, and reclaim policy of a volume.
/// </summary>
public sealed class VolumeDeclaration
{
    /// <summary>
    /// Gets the required storage capacity.
    /// </summary>
    public required VolumeSize Size { get; init; }

    /// <summary>
    /// Gets or sets how workloads may mount the volume.
    /// </summary>
    public VolumeAccessMode AccessMode { get; set; } = VolumeAccessMode.ReadWriteOnce;

    /// <summary>
    /// Gets or sets what happens to the volume when it is released.
    /// </summary>
    public VolumeReclaim Reclaim { get; set; } = VolumeReclaim.Delete;

    internal VolumeSpec ToSpec() => new()
    {
        CapacityBytes = Size.Bytes,
        AccessMode = AccessMode,
        Reclaim = Reclaim,
    };
}
