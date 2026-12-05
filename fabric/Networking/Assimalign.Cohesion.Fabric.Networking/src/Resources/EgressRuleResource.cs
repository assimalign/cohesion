using System;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Declares which outside host and port a resource can reach through an egress gateway.
/// </summary>
public sealed class EgressRuleResource : Resource
{
    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    /// <summary>
    /// Creates a rule for an outbound destination.
    /// </summary>
    public EgressRuleResource(
        ResourceName name,
        IResource from,
        NetworkingGatewayReference<EgressGatewayResource> through,
        ResourceValue<string> host,
        int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = NetworkingResourceTypes.EgressRules;
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(through);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        NetworkingHost.Validate(host, nameof(host));

        From = from;
        ThroughReference = through;
        Host = host;
        Port = port;
    }

    /// <summary>
    /// Gets the resource that may send outbound traffic.
    /// </summary>
    public IResource From { get; }

    /// <summary>
    /// Gets the gateway through which outbound traffic leaves.
    /// </summary>
    public EgressGatewayResource Through => ThroughReference.Resource;

    /// <summary>
    /// Gets the typed gateway reference and its scope for an imported gateway.
    /// </summary>
    public NetworkingGatewayReference<EgressGatewayResource> ThroughReference { get; }

    /// <summary>
    /// Gets the destination host name or output reference.
    /// </summary>
    public ResourceValue<string> Host { get; }

    /// <summary>
    /// Gets the destination port number.
    /// </summary>
    public int Port { get; }
}
