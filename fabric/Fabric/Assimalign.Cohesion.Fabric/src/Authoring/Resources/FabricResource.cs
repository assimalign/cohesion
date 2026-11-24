namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides the base for portable resources implemented by the target platform.
/// </summary>
public abstract class FabricResource : Resource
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
