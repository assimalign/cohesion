using System;
using System.Globalization;

using ErrorMessages = Assimalign.Cohesion.Fabric.Programs.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Mounts a volume at an absolute path in a workload.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost constructs a mount with target-typed new(...).
public sealed class Mount
{
    /// <summary>Initializes a volume mount.</summary>
    /// <param name="volume">The volume to mount.</param>
    /// <param name="path">The absolute path at which to mount the volume.</param>
    /// <exception cref="ArgumentException">The volume or path is null, or the path is relative.</exception>
    public Mount(VolumeResource volume, string path)
    {
        if (volume is null || path is null)
        {
            throw new ArgumentException(ErrorMessages.MountIncomplete);
        }
        Volume = volume;
        Path = path.StartsWith('/') ? path : throw new ArgumentException(
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.MountPathInvalid, path));
    }

    /// <summary>Gets the volume to mount.</summary>
    public VolumeResource Volume { get; }

    /// <summary>Gets the absolute mount path.</summary>
    public string Path { get; }
}
