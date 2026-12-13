using System;
using System.Net;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public class SqlDatabaseServerLifecycleTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - SQL server exposes the TCP address assigned at bind")]
    public async Task StartAsync_EphemeralPort_ShouldExposeBoundEndPoint()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("server-endpoint", new());
        var listener = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var server = SqlDatabaseServer.Create(engine, new() { Listener = listener });

        // Act
        await server.StartAsync(TestTimeout.Token());
        var bound = server.EndPoint;
        await server.StopAsync(TestTimeout.Token());

        // Assert
        bound.ShouldBe(listener.EndPoint);
        bound.ShouldBeOfType<IPEndPoint>().Port.ShouldBeGreaterThan(0);
        server.EndPoint.ShouldBeSameAs(bound);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - StartAsync: Should wait for listener bind")]
    public async Task StartAsync_WhileListenerBindIsPending_ShouldWaitForBind()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("server-bind-gate", new SqlDatabaseEngineOptions());
        var listener = new ControlledConnectionListener();
        await using var server = SqlDatabaseServer.Create(engine, new SqlDatabaseServerOptions { Listener = listener });

        // Act
        Task startTask = server.StartAsync(TestTimeout.Token());
        await listener.BindStarted.WaitAsync(TestTimeout.Token());

        try
        {
            // Assert
            startTask.IsCompleted.ShouldBeFalse();
            listener.AcceptCount.ShouldBe(0);
        }
        finally
        {
            listener.CompleteBind();
        }

        await startTask.WaitAsync(TestTimeout.Token());
        listener.AcceptCount.ShouldBeGreaterThan(0);
        await server.StopAsync(TestTimeout.Token());
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - StartAsync: Bind failure should propagate and release listener")]
    public async Task StartAsync_WhenListenerBindFails_ShouldPropagateAndReleaseListener()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("server-bind-failure", new SqlDatabaseEngineOptions());
        var listener = new ControlledConnectionListener();
        await using var server = SqlDatabaseServer.Create(engine, new SqlDatabaseServerOptions { Listener = listener });
        var expected = new InvalidOperationException("Bind failed.");

        // Act
        Task startTask = server.StartAsync(TestTimeout.Token());
        await listener.BindStarted.WaitAsync(TestTimeout.Token());
        listener.CompleteBind(expected);
        InvalidOperationException actual = await Should.ThrowAsync<InvalidOperationException>(async () => await startTask);

        // Assert
        actual.ShouldBeSameAs(expected);
        listener.IsDisposed.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - StopAsync: Fresh server should bind the stopped server's TCP port")]
    public async Task StopAsync_WithBoundTcpListener_ShouldAllowFreshServerToBindSamePort()
    {
        // Arrange
        await using var firstEngine = SqlDatabaseEngine.Create("server-port-first", new SqlDatabaseEngineOptions());
        TcpConnectionListener firstListener = TcpConnectionListener.Create(
            options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var firstServer = SqlDatabaseServer.Create(
            firstEngine,
            new SqlDatabaseServerOptions { Listener = firstListener });

        await firstServer.StartAsync(TestTimeout.Token());
        IPEndPoint fixedEndPoint = firstListener.EndPoint.ShouldBeOfType<IPEndPoint>();

        // Act
        await firstServer.StopAsync(TestTimeout.Token());

        await using var secondEngine = SqlDatabaseEngine.Create("server-port-second", new SqlDatabaseEngineOptions());
        TcpConnectionListener secondListener = TcpConnectionListener.Create(
            options => options.EndPoint = fixedEndPoint);
        await using var secondServer = SqlDatabaseServer.Create(
            secondEngine,
            new SqlDatabaseServerOptions { Listener = secondListener });
        await secondServer.StartAsync(TestTimeout.Token());

        // Assert
        secondListener.EndPoint.ShouldBe(fixedEndPoint);
        await secondServer.StopAsync(TestTimeout.Token());
    }
}
