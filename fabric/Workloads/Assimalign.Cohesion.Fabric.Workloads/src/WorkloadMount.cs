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
