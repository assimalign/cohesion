namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the common resource type for volumes that programs can mount.
/// </summary>
public abstract class VolumeResource : FabricResource, IVolumeResource
{
    /// <summary>
    /// Initializes a portable volume resource.
    /// </summary>
    /// <param name="identity">The identity of the resource.</param>
    protected VolumeResource(ResourceIdentity identity) : base(identity)
    {
    }
}
