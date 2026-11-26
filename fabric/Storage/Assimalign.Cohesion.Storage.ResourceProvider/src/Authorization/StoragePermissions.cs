using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides permissions for volumes.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete group carries the area's named permission catalog.
public sealed class StoragePermissions : Permission.Group
{
    internal StoragePermissions()
    {
    }

    /// <summary>Gets the permission to read a volume.</summary>
    public Permission Read => Define(Volume.Type, "read");

    /// <summary>Gets the permission to pause a volume.</summary>
    public Permission Pause => Define(Volume.Type, "actions/pause", sensitive: true);

    /// <summary>Gets the permission to resume a volume.</summary>
    public Permission Resume => Define(Volume.Type, "actions/resume", sensitive: true);
}
