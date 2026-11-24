using System;
using System.Globalization;

using Assimalign.Cohesion.Networking;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares the port and optional host of a gateway listener.
/// </summary>
public sealed class GatewayListener
{
    private int _port;
    private PortableValue<string>? _host;

    /// <summary>Sets the required listener port number.</summary>
    /// <exception cref="ArgumentException">The port is outside the range 1 to 65535.</exception>
    public required int Port
    {
        init => _port = value is >= 1 and <= 65535 ? value : throw new ArgumentException(
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.NetworkingPortNumberInvalid, value));
    }

    /// <summary>Sets the host name.</summary>
    /// <exception cref="ArgumentException">The host is null.</exception>
    public PortableValue<string> Host { init => _host = Declared.NotNull(value, "Host"); }

    internal int DeclaredPort => _port;
    internal PortableValue<string>? DeclaredHost => _host;

    /// <inheritdoc />
    public override string ToString() => $"{_port} {_host?.Describe()}";
}
