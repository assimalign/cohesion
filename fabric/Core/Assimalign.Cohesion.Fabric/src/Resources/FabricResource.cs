namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the base for portable resources implemented by the target platform.
/// </summary>
public abstract class FabricResource : Resource, IFabricResource
{
    /// <summary>
    /// Initializes a resource implemented by the target platform.
    /// </summary>
    /// <param name="identity">The identity of the resource.</param>
    protected FabricResource(ResourceIdentity identity) : base(identity)
    {
        identity.IsFabric = true;
    }
}
