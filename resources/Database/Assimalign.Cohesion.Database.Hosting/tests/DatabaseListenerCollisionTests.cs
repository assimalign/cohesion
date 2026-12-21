using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp;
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
        // Arrange: the first server owns the bound listener through startup and rollback.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var first = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await first.BindAsync(guard.Token);
        int port = ((IPEndPoint)first.EndPoint).Port;
        var endpoint = new Uri($"tcp://127.0.0.1:{port}");
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddSqlEngine("orders", sql =>
        {
            sql.AddServer(options => options.Listener = first);
            if (!twoEngines) { sql.AddServer(options => options.Listen(endpoint)); }
        });
        if (twoEngines) { builder.AddSqlEngine("audit", sql => sql.AddServer(options => options.Listen(endpoint))); }
        await using DatabaseApplication application = builder.Build();

        // Act
        var failure = await Should.ThrowAsync<SocketException>(() => ((IHost)application).StartAsync(guard.Token));

        // Assert
        failure.SocketErrorCode.ShouldBe(SocketError.AddressAlreadyInUse);
        application.Context.Servers[0].EndPoint.ShouldBe(first.EndPoint);
        application.Context.Servers[1].EndPoint.ShouldBeNull();
        application.Context.State.ShouldBe(HostState.Failed);
        using var peer = new TcpClient();
        var refusal = await Should.ThrowAsync<SocketException>(async () => await peer.ConnectAsync(IPAddress.Loopback, port, guard.Token));
        refusal.SocketErrorCode.ShouldBe(SocketError.ConnectionRefused);
    }
}
