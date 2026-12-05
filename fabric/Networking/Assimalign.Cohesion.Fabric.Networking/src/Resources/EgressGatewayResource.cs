namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Declares a shared exit point for outbound traffic.
/// </summary>
public sealed class EgressGatewayResource : Resource
{
    /// <summary>
    /// Creates an outbound gateway.
    /// </summary>
    public EgressGatewayResource(ResourceName name) : base(name, NetworkingResourceTypes.EgressGateways)
    {
    }
}
