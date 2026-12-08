using System;

using Assimalign.Cohesion.Fabric.Networking.Internal;

namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Declares a port and optional host for a gateway listener.
/// </summary>
public sealed record GatewayListener
{
    private int _port;
    private ResourceValue<string>? _host;

    /// <summary>
    /// Gets the port number on which the gateway receives traffic.
    /// </summary>
    public required int Port
    {
        get => _port;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 65535);
            _port = value;
        }
    }

    /// <summary>
    /// Gets the host name or output reference used to select traffic.
    /// </summary>
    public ResourceValue<string>? Host
    {
        get => _host;
        init
        {
            NetworkingHost.Validate(value, nameof(Host), allowWildcard: true);
            _host = value;
        }
    }
}
