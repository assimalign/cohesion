namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides permissions for volumes.
/// </summary>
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
