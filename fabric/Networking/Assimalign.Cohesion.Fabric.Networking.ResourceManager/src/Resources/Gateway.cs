using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents a shared entry point with named listeners.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API uses a concrete resource handle to expose its type-specific members.
public sealed class Gateway : FabricResource, INetworkEndpointResource
{
    internal static ResourceTypeName Type => "Cohesion.Networking/gateways";

    internal Gateway(ResourceIdentity identity) : base(identity)
    {
    }

    /// <summary>
    /// Gets the address output.
    /// </summary>
    public Output<string> Address => OutputOf<string>("address");
}
