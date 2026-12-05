namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// The resource types the Networking area serves.
/// </summary>
public static class NetworkingResourceTypes
{
    /// <summary>
    /// <c>cohesion.networking/exposure</c>: who may reach a workload's port.
    /// </summary>
    public static ResourceCategory Exposures { get; } = new("cohesion.networking", "exposure");

    /// <summary>
    /// The category for entry points with named listeners.
    /// </summary>
    public static ResourceCategory Gateways { get; } = new("cohesion.networking", "gateway");

    /// <summary>
    /// The category for shared outbound gateways.
    /// </summary>
    public static ResourceCategory EgressGateways { get; } = new("cohesion.networking", "egressGateway");

    /// <summary>
    /// The category for rules that authorize outbound traffic.
    /// </summary>
    public static ResourceCategory EgressRules { get; } = new("cohesion.networking", "egressRule");
}
