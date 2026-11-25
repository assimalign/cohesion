using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed class DatabaseListenerCollisionTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Duplicate explicit endpoints roll back both composition shapes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_DuplicateExplicitEndpoint_ShouldFailAndReleaseFirstListener(bool twoEngines)
    {
        // Arrange: release the reserved address only after both servers are composed.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        var endpoint = new Uri($"tcp://127.0.0.1:{port}");
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddSql("orders", sql =>
        {
            sql.AddServer(options => options.Listen(endpoint));
            if (!twoEngines) { sql.AddServer(options => options.Listen(endpoint)); }
        });
        if (twoEngines) { builder.AddSql("audit", sql => sql.AddServer(options => options.Listen(endpoint))); }
        await using DatabaseApplication application = builder.Build();
        reservation.Stop();

        // Act
        var failure = await Should.ThrowAsync<SocketException>(() => ((IHost)application).StartAsync(guard.Token));

        // Assert
        failure.SocketErrorCode.ShouldBe(SocketError.AddressAlreadyInUse);
        application.Context.State.ShouldBe(HostState.Failed);
        using var peer = new TcpClient();
        var refusal = await Should.ThrowAsync<SocketException>(async () => await peer.ConnectAsync(IPAddress.Loopback, port, guard.Token));
        refusal.SocketErrorCode.ShouldBe(SocketError.ConnectionRefused);
    }
}
