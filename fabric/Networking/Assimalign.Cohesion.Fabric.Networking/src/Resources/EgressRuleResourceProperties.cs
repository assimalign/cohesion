namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// The desired state of a <c>cohesion.networking/egressRule</c> resource: a destination one resource may reach through
/// an egress gateway.
/// </summary>
/// <remarks>
/// The values are checked when the model is admitted, by <see cref="EgressRuleResource.ValidateAsync"/>, and not when they are set.
/// </remarks>
public sealed class EgressRuleResourceProperties : ResourceProperties
{
    /// <summary>
    /// Gets or sets the ID of the resource whose traffic the rule allows. It must be declared in the same model.
    /// </summary>
    public ResourceId From { get; set; }

    /// <summary>
    /// Gets or sets the egress gateway the traffic passes through.
    /// </summary>
    public NetworkingGatewayReference<EgressGatewayResource>? Through { get; set; }

    /// <summary>
    /// Gets or sets the destination host, a literal or an output reference.
    /// </summary>
    public ResourceValue<string>? Host { get; set; }

    /// <summary>
    /// Gets or sets the destination port, from 1 to 65535.
    /// </summary>
    public int Port { get; set; }
}
