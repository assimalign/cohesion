using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents permission for a physical resource to reach an outside host through an egress gateway.
/// </summary>
public sealed class EgressRule : FabricResource
{
    internal static ResourceTypeName Type => "Cohesion.Networking/egressRules";

    internal EgressRule(ResourceIdentity identity) : base(identity)
    {
    }
}
