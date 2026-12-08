using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Networking.Internal;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Represents a destination outside the platform that one resource may reach through an egress gateway.
/// </summary>
/// <remarks>
/// The rule writes itself to a resource model document as <c>from</c> (a resource ID), <c>through</c>
/// (<c>{ "resource": ID, "application": ID }</c>), <c>host</c> and <c>port</c>. <c>from</c> is required on read.
/// </remarks>
public sealed class EgressRuleResource : Resource<EgressRuleResourceProperties>, IResourceReadable<EgressRuleResource>
{
    private const string fromField = "from";
    private const string throughField = "through";
    private const string hostField = "host";
    private const string portField = "port";

    /// <summary>
    /// Creates an egress rule with default properties.
    /// </summary>
    /// <param name="name">The rule name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public EgressRuleResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = ResourceCategory.NetworkingEgressRule;
        Properties = new EgressRuleResourceProperties();
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    static ResourceCategory IResourceReadable<EgressRuleResource>.Category => ResourceCategory.NetworkingEgressRule;

    static EgressRuleResource IResourceReadable<EgressRuleResource>.Read(ResourceAddress address, ResourceModelReader reader)
    {
        var rule = new EgressRuleResource(address.Resource.Name);
        var properties = rule.Properties;
        properties.From = NetworkingDocument.ReadId(reader, fromField, address);
        properties.Through = NetworkingDocument.ReadGateway<EgressGatewayResource>(reader, throughField, address);
        properties.Host = NetworkingDocument.ReadHost(reader, hostField);
        var port = reader.ReadInt64(portField, 0);
        if (port is < int.MinValue or > int.MaxValue)
        {
            throw NetworkingDocument.Invalid(portField, address, port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        properties.Port = (int)port;
        return rule;
    }

    /// <inheritdoc />
    protected override void WriteProperties(ResourceModelWriter writer)
    {
        writer.WriteString(fromField, Properties.From.Value);
        NetworkingDocument.WriteGateway(writer, throughField, Properties.Through);
        NetworkingDocument.WriteHost(writer, hostField, Properties.Host);
        writer.WriteNumber(portField, Properties.Port);
    }

    /// <inheritdoc />
    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn)
        => new EgressRuleResourceDefinition(this, dependsOn);
}
