using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database;

namespace Assimalign.Cohesion.Ide.Database.Tests;

internal sealed class DatabaseProgram : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("cohesion-ide-");
    private TcpConnectionListener? _listener;

    internal string RootPath => _root.FullName;

    internal void Configure(DatabaseServerOptions options)
    {
        // Database.Tcp's Listen(Uri) requires a positive port. Supply its TCP listener
        // explicitly so the OS chooses a free port at bind time without a reservation race.
        _listener = TcpConnectionListener.Create(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        options.Listener = _listener;
    }

    internal async Task<string> StartAsync(DatabaseEngine engine, CancellationToken cancellationToken = default)
    {
        await engine.Servers.Single().StartAsync(cancellationToken);
        var endpoint = _listener.ShouldNotBeNull().EndPoint.ShouldBeOfType<IPEndPoint>();
        endpoint.Port.ShouldBeGreaterThan(0);
        return endpoint.ToString();
    }

    // The engine owns the server and listener and is disposed before this directory.
    public void Dispose() => _root.Delete(recursive: true);
}
