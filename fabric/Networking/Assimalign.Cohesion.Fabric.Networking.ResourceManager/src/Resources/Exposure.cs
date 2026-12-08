using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.Networking.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents a program exposure.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API uses a concrete resource handle to expose its type-specific members.
public sealed class Exposure : FabricResource
{
    internal static ResourceTypeName Type => NetworkingResourceTypes.Exposures;

    internal Exposure(ResourceIdentity identity) : base(identity)
    {
    }

    /// <summary>
    /// Gets the address output.
    /// </summary>
    public Output<string> Address => OutputOf<string>("address");
}
