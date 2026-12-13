using System;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Represents a gateway through which workloads reach destinations outside the platform.
/// </summary>
/// <remarks>
/// The egress gateway uses an empty properties object in resource model documents and the base resource definition.
/// </remarks>
public sealed class EgressGatewayResource : Resource<EgressGatewayResourceProperties>
{
    /// <summary>
    /// Creates an egress gateway.
    /// </summary>
    /// <param name="name">The gateway name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public EgressGatewayResource(ResourceName name)
        : base(name, ResourceCategory.NetworkingEgressGateway, new EgressGatewayResourceProperties())
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
    }
}
