namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel;

/// <summary>
/// The resource categories the Storage area serves.
/// </summary>
public static class StorageResourceTypes
{
    /// <summary>
    /// <c>cohesion.storage/volume</c>: storage that outlives the workloads that mount it.
    /// </summary>
    public static ResourceCategory Volumes { get; } = new("cohesion.storage", "volume");
}
