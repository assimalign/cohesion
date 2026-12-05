using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Declares how traffic reaches named ports on a resource.
/// </summary>
public sealed class ExposureResource : Resource
{
    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    /// <summary>
    /// Creates a direct exposure or a route through a gateway.
    /// </summary>
    public ExposureResource(
        ResourceName name,
        IResource target,
        IReadOnlyList<string> ports,
        ExposureVisibility? visibility = null,
        NetworkingGatewayReference<GatewayResource>? gateway = null,
        ResourceValue<string>? host = null,
        string? path = null,
        bool stripPrefix = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = NetworkingResourceTypes.Exposures;
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(ports);
        if (ports.Count == 0)
        {
            throw new ArgumentException("An exposure needs at least one named target port.", nameof(ports));
        }

        if (gateway is null && (host is not null || path is not null || stripPrefix))
        {
            throw new ArgumentException("Host, path, and prefix stripping require a gateway.", nameof(gateway));
        }

        if (gateway is not null && visibility is not null)
        {
            throw new ArgumentException("The gateway controls the visibility of a routed exposure.", nameof(visibility));
        }

        if (visibility is { } directVisibility && !Enum.IsDefined(directVisibility))
        {
            throw new ArgumentOutOfRangeException(nameof(visibility));
        }

        if (path is not null && !path.StartsWith('/'))
        {
            throw new ArgumentException("An exposure route must start with '/'.", nameof(path));
        }

        if (stripPrefix && path is null or "/")
        {
            throw new ArgumentException("Prefix stripping requires a route prefix.", nameof(path));
        }

        NetworkingHost.Validate(host, nameof(host));
        var namedPorts = new HashSet<string>(StringComparer.Ordinal);
        var portSnapshot = new List<string>(ports.Count);
        foreach (var port in ports)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(port, nameof(ports));
            if (!namedPorts.Add(port))
            {
                throw new ArgumentException($"Port '{port}' is exposed more than once.", nameof(ports));
            }

            portSnapshot.Add(port);
        }

        Target = target;
        Ports = portSnapshot.AsReadOnly();
        Visibility = gateway is null ? visibility ?? ExposureVisibility.Internal : null;
        GatewayReference = gateway;
        Host = host;
        Path = path;
        StripPrefix = stripPrefix;
    }

    /// <summary>
    /// Gets the resource whose ports are exposed.
    /// </summary>
    public IResource Target { get; }

    /// <summary>
    /// Gets the port names declared on the target.
    /// </summary>
    public IReadOnlyList<string> Ports { get; }

    /// <summary>
    /// Gets the visibility for a direct exposure, when applicable.
    /// </summary>
    public ExposureVisibility? Visibility { get; }

    /// <summary>
    /// Gets the gateway for a routed exposure, when applicable.
    /// </summary>
    public GatewayResource? Gateway => GatewayReference?.Resource;

    /// <summary>
    /// Gets the typed gateway reference and its scope for an imported gateway.
    /// </summary>
    public NetworkingGatewayReference<GatewayResource>? GatewayReference { get; }

    /// <summary>
    /// Gets the route host name or output reference.
    /// </summary>
    public ResourceValue<string>? Host { get; }

    /// <summary>
    /// Gets the route path, if supplied.
    /// </summary>
    public string? Path { get; }

    /// <summary>
    /// Gets whether to remove the route prefix before forwarding.
    /// </summary>
    public bool StripPrefix { get; }
}
