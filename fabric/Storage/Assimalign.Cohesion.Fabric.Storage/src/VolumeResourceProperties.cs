namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel;

/// <summary>
/// The desired state of a <c>cohesion.storage/volume</c> resource: storage that outlives the workloads that mount it.
/// </summary>
/// <remarks>
/// The values are checked when the resource manager admits the model, by <see cref="VolumeResource.ValidateAsync"/>, and not
/// when they are set.
/// </remarks>
public sealed class VolumeResourceProperties : ResourceProperties
{
    /// <summary>
    /// Gets or sets the capacity the volume requests, in bytes. It must be above zero.
    /// </summary>
    public long CapacityBytes { get; set; }

    /// <summary>
    /// Gets or sets how workloads may mount the volume. The default is <see cref="VolumeAccessMode.ReadWriteOnce"/>.
    /// </summary>
    public VolumeAccessMode AccessMode { get; set; } = VolumeAccessMode.ReadWriteOnce;

    /// <summary>
    /// Gets or sets what happens to the volume when it is released. The default is <see cref="VolumeReclaim.Delete"/>.
    /// </summary>
    public VolumeReclaim Reclaim { get; set; } = VolumeReclaim.Delete;
}
