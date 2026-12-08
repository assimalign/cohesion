using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Networking.Internal;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Represents an ingress gateway that routes traffic to exposures.
/// </summary>
/// <remarks>
/// The gateway writes itself to a resource model document as <c>listeners</c>, an object keyed by listener name whose
/// values are <c>{ "port": 443, "host": "*.example.com" }</c>. <c>port</c> is required and <c>host</c> is a literal or an
/// output reference.
/// </remarks>
public sealed class GatewayResource : Resource<GatewayResourceProperties>, IResourceReadable<GatewayResource>
{
    private const string listenersField = "listeners";
    private const string portField = "port";
    private const string hostField = "host";

    /// <summary>
    /// Creates a gateway with no listeners.
    /// </summary>
    /// <param name="name">The gateway name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public GatewayResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = ResourceCategory.NetworkingGateway;
        Properties = new GatewayResourceProperties();
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    static ResourceCategory IResourceReadable<GatewayResource>.Category => ResourceCategory.NetworkingGateway;

    static GatewayResource IResourceReadable<GatewayResource>.Read(ResourceAddress address, ResourceModelReader reader)
    {
        var gateway = new GatewayResource(address.Resource.Name);
        if (!reader.TryReadProperty(listenersField, out var listeners) || listeners.IsNull)
        {
            return gateway;
        }
        foreach (var (name, listener) in listeners.ReadProperties())
        {
            var path = $"{listenersField}.{name}";
            if (listener.IsNull || !listener.TryReadProperty(portField, out var port) || port.IsNull)
            {
                throw NetworkingDocument.Required($"{path}.{portField}", address);
            }
            var number = port.ReadInt64();
            var host = NetworkingDocument.ReadHost(listener, hostField);
            try
            {
                gateway.Properties.Listeners[name] = new GatewayListener { Port = checked((int)number), Host = host };
            }
            catch (Exception exception) when (exception is ArgumentException or OverflowException)
            {
                throw NetworkingDocument.Invalid(path, address, exception.Message, exception);
            }
        }
        return gateway;
    }

    /// <inheritdoc />
    protected override void WriteProperties(ResourceModelWriter writer)
    {
        writer.WriteStartObject(listenersField);
        foreach (var (name, listener) in Properties.Listeners)
        {
            writer.WriteStartObject(name);
            writer.WriteNumber(portField, listener.Port);
            NetworkingDocument.WriteHost(writer, hostField, listener.Host);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    /// <inheritdoc />
    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn)
        => new GatewayResourceDefinition(this, dependsOn);
}
