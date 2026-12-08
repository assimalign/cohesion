using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents a shared exit point for outbound traffic.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API uses a concrete resource handle to expose its type-specific members.
public sealed class EgressGateway : FabricResource, INetworkEndpointResource
{
    internal static ResourceTypeName Type => "Cohesion.Networking/egressGateways";

    internal EgressGateway(ResourceIdentity identity) : base(identity)
    {
    }

    /// <summary>
    /// Gets the outbound addresses output.
    /// </summary>
    public Output<string> Addresses => OutputOf<string>("addresses");
}
