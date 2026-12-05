using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel;

/// <summary>
/// The desired state of a <c>Cohesion.Storage/volumes</c> resource: storage that outlives the
/// workloads that mount it.
/// </summary>
/// <remarks>
/// Workloads can reference the volume by its resource ID.
/// </remarks>
public sealed record VolumeSpec
{
    /// <summary>
    /// Gets the capacity the volume requests, in bytes.
    /// </summary>
    public required long CapacityBytes { get; init; }

    /// <summary>
    /// Gets how workloads may mount the volume.
    /// </summary>
    public VolumeAccessMode AccessMode { get; init; } = VolumeAccessMode.ReadWriteOnce;

    /// <summary>
    /// Gets what happens to the volume when it is released.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public VolumeReclaim Reclaim { get; init; } = VolumeReclaim.Delete;
}
