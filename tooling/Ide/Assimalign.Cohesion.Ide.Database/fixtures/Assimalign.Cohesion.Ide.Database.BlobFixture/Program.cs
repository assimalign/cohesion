using System;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Blob;

namespace Assimalign.Cohesion.Ide.Database.BlobFixture;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = startup.Token;
        await using var engine = BlobDatabaseEngine.Create("ide-blob-fixture", new() { RootPath = args[0] });
        var database = await engine.CreateDatabaseAsync("uploads", token);
        await using (var session = await database.CreateSessionAsync(token))
        {
            await session.CreateContainerAsync("files", token);
        }

        // Request an ephemeral port so parallel test jobs can start independent fixtures.
        var listener = TcpConnectionListener.Create(tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var server = BlobDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(token);
        int port = ((IPEndPoint)listener.EndPoint).Port;
        Console.WriteLine("READY|" + port.ToString(CultureInfo.InvariantCulture));
        await Console.In.ReadLineAsync();
    }
}
