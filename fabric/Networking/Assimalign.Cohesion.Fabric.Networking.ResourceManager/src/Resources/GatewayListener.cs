using System;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Providers.Internal;

using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares the port and optional host of a gateway listener.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class GatewayListener
{
    private int _port;
    private PortableValue<string>? _host;

    /// <summary>
    /// Sets the required listener port number.
    /// </summary>
    /// <exception cref="ArgumentException">The port is outside the range 1 to 65535.</exception>
    public required int Port
    {
        init => _port = value is >= 1 and <= 65535 ? value : throw new ArgumentException(
            string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.NetworkingPortNumberInvalid, value));
    }

    /// <summary>
    /// Sets the host name.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The host is null.</exception>
    public PortableValue<string> Host { init => _host = FabricDeclarationException.ThrowIfNullDeclarationMember(value, "Host"); }

    internal int DeclaredPort => _port;
    internal PortableValue<string>? DeclaredHost => _host;

    /// <inheritdoc />
    public override string ToString() => $"{_port} {((IFabricDeclaredValue<string>?)_host)?.Describe()}";
}
