namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// The resource types the Networking area serves.
/// </summary>
public static class NetworkingResourceTypes
{
    /// <summary>
    /// <c>Cohesion.Networking/exposures</c>: who may reach a workload's port.
    /// </summary>
    public static ResourceCategory Exposures { get; } = new("Cohesion.Networking", "exposures");

    /// <summary>
    /// The category for entry points with named listeners.
    /// </summary>
    public static ResourceCategory Gateways { get; } = new("Cohesion.Networking", "gateways");

    /// <summary>
    /// The category for shared outbound gateways.
    /// </summary>
    public static ResourceCategory EgressGateways { get; } = new("Cohesion.Networking", "egressGateways");

    /// <summary>
    /// The category for rules that authorize outbound traffic.
    /// </summary>
    public static ResourceCategory EgressRules { get; } = new("Cohesion.Networking", "egressRules");
}
