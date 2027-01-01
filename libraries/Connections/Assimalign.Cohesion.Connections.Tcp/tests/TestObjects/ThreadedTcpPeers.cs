using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.Tcp.Internal;

namespace Assimalign.Cohesion.Connections.Tcp.Tests.TestObjects;

/// <summary>
/// Owns both ends of one or more connections made over the same listener.
/// </summary>
internal sealed class ThreadedTcpPeers : IAsyncDisposable
{
    private readonly List<ThreadedTcpConnection> _clients = [];
    private readonly List<ThreadedTcpConnection> _servers = [];

    private ThreadedTcpPeers()
    {
    }

    internal IReadOnlyList<ThreadedTcpConnection> Clients => _clients;
    internal IReadOnlyList<ThreadedTcpConnection> Servers => _servers;
    internal ThreadedTcpConnection Client => _clients[0];
    internal ThreadedTcpConnection Server => _servers[0];

    internal static async Task<ThreadedTcpPeers> ConnectAsync(int count, CancellationToken cancellationToken = default)
    {
        await using var listener = TcpTestTransport.CreateListener(new IPEndPoint(IPAddress.Loopback, 0), true);
        await listener.BindAsync(cancellationToken);
        var factory = TcpTestTransport.CreateFactory(true);
        ThreadedTcpPeers peers = new();
        try
        {
            for (int i = 0; i < count; i++)
            {
                var accepting = listener.AcceptAsync(cancellationToken);
                peers._clients.Add((ThreadedTcpConnection)await factory.ConnectAsync(listener.EndPoint, cancellationToken));
                peers._servers.Add((ThreadedTcpConnection)await accepting);
            }

            return peers;
        }
        catch
        {
            await peers.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
        {
            await client.DisposeAsync();
        }

        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }
    }
}
