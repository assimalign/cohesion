using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents a shared exit point for outbound traffic.
/// </summary>
public sealed class EgressGateway : FabricResource, INetworkPeer
{
    internal static ResourceTypeName Type => "Cohesion.Networking/egressGateways";

    internal EgressGateway(ResourceIdentity identity) : base(identity)
    {
    }

    /// <summary>Gets the outbound addresses output.</summary>
    public Output<string> Addresses => OutputOf<string>("addresses");
}
