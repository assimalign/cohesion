using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Networking.Internal;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Represents named ports of a resource made reachable directly or through a gateway.
/// </summary>
/// <remarks>
/// The exposure writes itself to a resource model document as <c>target</c> (a resource ID), <c>ports</c>,
/// <c>visibility</c> (by name), <c>gateway</c> (<c>{ "resource": ID, "application": ID }</c>, the application only for a
/// remote gateway), <c>host</c>, <c>path</c> and <c>stripPrefix</c>. Only <c>target</c> is required on read.
/// </remarks>
public sealed class ExposureResource : Resource<ExposureResourceProperties>, IResourceReadable<ExposureResource>
{
    private const string targetField = "target";
    private const string portsField = "ports";
    private const string visibilityField = "visibility";
    private const string gatewayField = "gateway";
    private const string hostField = "host";
    private const string pathField = "path";
    private const string stripPrefixField = "stripPrefix";

    /// <summary>
    /// Creates an exposure with default properties.
    /// </summary>
    /// <param name="name">The exposure name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public ExposureResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = ResourceCategory.NetworkingExposure;
        Properties = new ExposureResourceProperties();
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    static ResourceCategory IResourceReadable<ExposureResource>.Category => ResourceCategory.NetworkingExposure;

    static ExposureResource IResourceReadable<ExposureResource>.Read(ResourceAddress address, ResourceModelReader reader)
    {
        var exposure = new ExposureResource(address.Resource.Name);
        var properties = exposure.Properties;
        properties.Target = NetworkingDocument.ReadId(reader, targetField, address);
        if (reader.TryReadProperty(portsField, out var ports) && !ports.IsNull)
        {
            foreach (var port in ports.ReadItems())
            {
                properties.Ports.Add(port.ReadString());
            }
        }
        properties.Visibility = NetworkingDocument.ReadEnum<ExposureVisibility>(reader, visibilityField, address);
        properties.Gateway = NetworkingDocument.ReadGateway<GatewayResource>(reader, gatewayField, address);
        properties.Host = NetworkingDocument.ReadHost(reader, hostField);
        properties.Path = reader.ReadString(pathField);
        properties.StripPrefix = reader.ReadBoolean(stripPrefixField, false);
        return exposure;
    }

    /// <inheritdoc />
    protected override void WriteProperties(ResourceModelWriter writer)
    {
        writer.WriteString(targetField, Properties.Target.Value);
        writer.WriteStartArray(portsField);
        foreach (var port in Properties.Ports)
        {
            writer.WriteString(port);
        }
        writer.WriteEndArray();
        writer.WriteString(visibilityField, Properties.Visibility?.ToString());
        NetworkingDocument.WriteGateway(writer, gatewayField, Properties.Gateway);
        NetworkingDocument.WriteHost(writer, hostField, Properties.Host);
        writer.WriteString(pathField, Properties.Path);
        writer.WriteBoolean(stripPrefixField, Properties.StripPrefix);
    }

    /// <inheritdoc />
    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn)
        => new ExposureResourceDefinition(this, dependsOn);
}
