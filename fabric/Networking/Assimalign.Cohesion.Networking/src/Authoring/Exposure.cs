using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Networking;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents a program exposure.
/// </summary>
public sealed class Exposure : FabricResource
{
    internal static ResourceTypeName Type => NetworkingResourceTypes.Exposures;

    internal Exposure(ResourceIdentity identity) : base(identity)
    {
    }

    /// <summary>Gets the address output.</summary>
    public Output<string> Address => OutputOf<string>("address");
}
