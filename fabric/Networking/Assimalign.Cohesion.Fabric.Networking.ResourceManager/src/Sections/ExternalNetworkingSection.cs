using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// References gateways declared by another application.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class ExternalNetworkingSection
{
    private readonly IExternalApplicationResourceCollection _application;

    internal ExternalNetworkingSection(ExternalApplication application)
    {
        _application = application;
    }

    /// <summary>
    /// References a gateway in another application.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <returns>The referenced gateway.</returns>
    /// <exception cref="FabricDeclarationException">The resource name is invalid.</exception>
    public Gateway GetGateway(string name) => new(_application.Reference(Gateway.Type, name));

    /// <summary>
    /// References an egress gateway in another application.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <returns>The referenced egress gateway.</returns>
    /// <exception cref="FabricDeclarationException">The resource name is invalid.</exception>
    public EgressGateway GetEgressGateway(string name) => new(_application.Reference(EgressGateway.Type, name));
}
