namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Specifies how workloads may mount a declared volume.
/// </summary>
public enum VolumeAccessMode
{
    /// <summary>
    /// One instance may mount the volume for reading and writing.
    /// </summary>
    ReadWriteOnce,

    /// <summary>
    /// Many instances may mount the volume for reading and writing.
    /// </summary>
    ReadWriteMany = 2,
}
