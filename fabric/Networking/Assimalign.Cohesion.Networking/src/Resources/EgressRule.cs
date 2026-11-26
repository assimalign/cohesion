using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents permission for a physical resource to reach an outside host through an egress gateway.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API uses a concrete resource handle to expose its type-specific members.
public sealed class EgressRule : FabricResource
{
    internal static ResourceTypeName Type => "Cohesion.Networking/egressRules";

    internal EgressRule(ResourceIdentity identity) : base(identity)
    {
    }
}
