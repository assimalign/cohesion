using System;
using System.Globalization;
using System.Net;

using Assimalign.Cohesion.Connections.Tcp;

namespace Assimalign.Cohesion.Database.Internal;

internal static class DatabaseTcpEndpoint
{
    public static TcpConnectionListener CreateListener(Uri endpoint)
    {
        Uri.ThrowIfNotEndpoint(endpoint);
        IPAddress address = ResolveHost(endpoint.IdnHost);
        return TcpConnectionListener.Create(tcp =>
        {
            tcp.EndPoint = new IPEndPoint(address, endpoint.Port);
            tcp.UseConnectionThreads = true;
        });
    }

    private static IPAddress ResolveHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }

        if (host == "0.0.0.0")
        {
            return IPAddress.Any;
        }

        if (host is "[::]" or "::")
        {
            // TcpConnectionListener enables dual mode only for the IPv6Any instance. Parsing "::" creates another.
            return IPAddress.IPv6Any;
        }

        if (IPAddress.TryParse(host, out IPAddress? address))
        {
            return address;
        }

        throw new InvalidOperationException(
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.EndpointHostUnsupported, host));
    }
}
