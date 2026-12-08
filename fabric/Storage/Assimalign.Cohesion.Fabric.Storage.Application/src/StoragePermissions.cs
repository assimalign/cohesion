using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides the Storage operation names that Identity roles can grant.
/// </summary>
public static class StoragePermissions
{
    /// <summary>
    /// Gets the permission to read a volume.
    /// </summary>
    public static string Read { get; } = $"{StorageResourceTypes.Volumes}/read";

    /// <summary>
    /// Gets the permission to pause a volume.
    /// </summary>
    public static string Pause { get; } = $"{StorageResourceTypes.Volumes}/actions/pause";

    /// <summary>
    /// Gets the permission to resume a volume.
    /// </summary>
    public static string Resume { get; } = $"{StorageResourceTypes.Volumes}/actions/resume";
}
