// File-level namespace exception: AppHosts use this enum through their shared Providers import.
namespace Assimalign.Cohesion.Storage.ResourceModel;

/// <summary>
/// How workloads may mount a volume.
/// </summary>
public enum VolumeAccessMode
{
    /// <summary>
    /// One instance mounts it for reading and writing.
    /// </summary>
    ReadWriteOnce,

    /// <summary>
    /// Many instances mount it for reading and writing.
    /// </summary>
    ReadWriteMany = 2,
}
