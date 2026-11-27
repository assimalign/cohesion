namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the base for resources backed by one or more programs.
/// </summary>
public abstract class PhysicalResource : Resource, INetworkEndpointResource
{
    /// <summary>
    /// Initializes a program-backed resource.
    /// </summary>
    /// <param name="identity">The identity of the resource.</param>
    protected PhysicalResource(ResourceIdentity identity) : base(identity)
    {
    }
}
