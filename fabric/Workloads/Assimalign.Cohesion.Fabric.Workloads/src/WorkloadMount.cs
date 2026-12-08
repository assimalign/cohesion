using System;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Mounts a volume in the same resource model at a path inside the workload.
/// </summary>
public sealed record WorkloadMount
{
    /// <summary>
    /// Creates a mount for a volume resource.
    /// </summary>
    /// <param name="volume">The ID of the volume to mount.</param>
    /// <param name="path">The absolute path inside the workload. It starts with "/".</param>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="volume"/> has no value, or <paramref name="path"/> is empty, whitespace or does not start
    /// with "/".
    /// </exception>
    public WorkloadMount(ResourceId volume, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volume.Value, nameof(volume));
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path[0] != '/')
        {
            throw new ArgumentException(ErrorMessages.WorkloadMountPathInvalid, nameof(path));
        }

        Volume = volume;
        Path = path;
    }

    /// <summary>
    /// Gets the ID of the mounted volume.
    /// </summary>
    public ResourceId Volume { get; }

    /// <summary>
    /// Gets the mount path inside the workload.
    /// </summary>
    public string Path { get; }
}
