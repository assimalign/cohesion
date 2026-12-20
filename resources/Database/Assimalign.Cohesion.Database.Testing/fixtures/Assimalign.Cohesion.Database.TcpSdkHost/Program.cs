using System;
using System.Globalization;
using System.Net.Sockets;
using System.Threading;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Hosting;
using Assimalign.Cohesion.Database.KeyValuePair;

// This is a hang guard, not a timing assertion. The parent uses an explicit READY/STOP handshake.
using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(90));
const int maxAttempts = 5;
for (int attempt = 1; ; attempt++)
{
    // Listen(Uri) needs distinct positive ports. Let the actual servers bind them first.
    int keyValuePort = Random.Shared.Next(20000, 31998);
    int graphPort = keyValuePort + 1;
    int blobPort = keyValuePort + 2;
    Uri keyValueEndpoint = Uri.CreateEndpoint("cohesion-db", "127.0.0.1", keyValuePort);
    Uri graphEndpoint = Uri.CreateEndpoint("cohesion-db", "127.0.0.1", graphPort);
    Uri blobEndpoint = Uri.CreateEndpoint("cohesion-db", "127.0.0.1", blobPort);

    DatabaseApplicationBuilder builder = DatabaseApplication.CreateBuilder();
    builder.AddKeyValueEngine("tcp-key-value", engine =>
        engine.AddDatabase("app").AddServer(server => server.Listen(keyValueEndpoint)));
    builder.AddGraphEngine("tcp-graph", engine =>
        engine.AddDatabase("app").AddServer(server => server.Listen(graphEndpoint)));
    builder.AddBlobEngine("tcp-blob", engine =>
        engine.AddDatabase("app").AddServer(server => server.Listen(blobEndpoint)));

    await using DatabaseApplication application = builder.Build(lifetime.Token);
    IDatabaseApplication host = application;
    try
    {
        await host.StartAsync(lifetime.Token);
    }
    // A Windows-reserved port reports AccessDenied; treat it as occupied, as the earlier reservation did.
    catch (SocketException failure) when (failure.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
    {
        if (attempt >= maxAttempts)
        {
            throw new InvalidOperationException(
                $"The TCP fixture could not bind after {maxAttempts} attempts. Last ports were {keyValuePort}–{blobPort}.", failure);
        }
        continue;
    }

    try
    {
        Console.WriteLine(string.Join('|', "READY", keyValuePort.ToString(CultureInfo.InvariantCulture),
            graphPort.ToString(CultureInfo.InvariantCulture), blobPort.ToString(CultureInfo.InvariantCulture)));
        await Console.Out.FlushAsync(lifetime.Token);
        string? command = await Console.In.ReadLineAsync(lifetime.Token);
        if (!string.Equals(command, "STOP", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The TCP SDK fixture expected its STOP command.");
        }
    }
    finally
    {
        // Independent cleanup hang guard: an expired parent/lifetime token must not skip shutdown.
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await host.StopAsync(shutdown.Token);
    }
    Console.WriteLine("STOPPED");
    break;
}
