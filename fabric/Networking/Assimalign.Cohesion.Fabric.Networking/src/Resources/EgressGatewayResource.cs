using System;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Declares a shared exit point for outbound traffic.
/// </summary>
public sealed class EgressGatewayResource : Resource
{
    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    /// <summary>
    /// Creates an outbound gateway.
    /// </summary>
    public EgressGatewayResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = NetworkingResourceTypes.EgressGateways;
    }
}
