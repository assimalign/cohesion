using System;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Represents a gateway through which workloads reach destinations outside the platform.
/// </summary>
/// <remarks>
/// The egress gateway has no properties, so it writes an empty object to a resource model document. It has no rules,
/// so it uses the plain definition.
/// </remarks>
public sealed class EgressGatewayResource : Resource<EgressGatewayResourceProperties>, IResourceReadable<EgressGatewayResource>
{
    /// <summary>
    /// Creates an egress gateway.
    /// </summary>
    /// <param name="name">The gateway name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public EgressGatewayResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = ResourceCategory.NetworkingEgressGateway;
        Properties = new EgressGatewayResourceProperties();
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    static ResourceCategory IResourceReadable<EgressGatewayResource>.Category => ResourceCategory.NetworkingEgressGateway;

    static EgressGatewayResource IResourceReadable<EgressGatewayResource>.Read(ResourceAddress address, ResourceModelReader reader)
        => new(address.Resource.Name);

    /// <inheritdoc />
    protected override void WriteProperties(ResourceModelWriter writer)
    {
    }
}
