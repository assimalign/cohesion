using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql;

using Assimalign.Cohesion.Database.Sql.Protocol;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// Owner decision 39 of 2026-10-07: a failed transport dial reaches the caller of
/// <see cref="DatabaseClient.ConnectAsync"/> as a <see cref="DatabaseClientException"/> with
/// <see cref="ProtocolErrorCode.ConnectionFailure"/>, the endpoint in its message and the
/// transport's exception inside. The caller's cancellation and a disposed object pass through
/// unchanged.
/// </summary>
public sealed class DatabaseClientDialFailureTests
{
    private static readonly IPEndPoint _scriptedEndPoint = new(IPAddress.Loopback, DatabaseConnectionSettings.DefaultPort);

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Dial: a port nothing listens on fails with ConnectionFailure and the socket error")]
    public async Task ConnectAsync_NothingListening_ShouldThrowConnectionFailure()
    {
        // Arrange
        using var unreachable = new UnreachableEndPoint();
        await using var client = CreateClient(new TcpConnectionFactory(), unreachable.EndPoint);

        // Act
        var first = await Should.ThrowAsync<TestClientException>(async () =>
            await client.ConnectAsync(ClientTestHarness.Timeout()));

        // The pool holds one connection, so a second rent dials again only if the failed dial
        // released its slot; a leaked slot makes it wait until its token cancels instead.
        var second = await Should.ThrowAsync<TestClientException>(async () =>
            await client.ConnectAsync(ClientTestHarness.Timeout()));

        // Assert
        first.Code.ShouldBe(ProtocolErrorCode.ConnectionFailure);
        first.Message.ShouldContain(unreachable.EndPoint.ToString(), Case.Sensitive);
        first.InnerException.ShouldBeOfType<SocketException>().SocketErrorCode.ShouldBe(SocketError.ConnectionRefused);
        second.Code.ShouldBe(ProtocolErrorCode.ConnectionFailure);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Dial: a transport failure is wrapped with ConnectionFailure, the original inside")]
    [InlineData("socket")]
    [InlineData("io")]
    [InlineData("tls")]
    [InlineData("timeout")]
    [InlineData("aborted")]
    public async Task ConnectAsync_TransportFailure_ShouldWrapWithConnectionFailure(string failure)
    {
        // Arrange
        Exception original = failure switch
        {
            "socket" => new SocketException((int)SocketError.HostUnreachable),
            "io" => new IOException("The transport closed during the dial."),
            "tls" => new AuthenticationException("The remote certificate is invalid."),
            "timeout" => new TimeoutException("The connect timed out."),
            _ => new ConnectionAbortedException("The listener is gone."),
        };
        await using var client = CreateClient(ScriptedConnectionFactory.Failing(() => original), _scriptedEndPoint);

        // Act
        var exception = await Should.ThrowAsync<TestClientException>(async () =>
            await client.ConnectAsync(ClientTestHarness.Timeout()));

        // Assert
        exception.Code.ShouldBe(ProtocolErrorCode.ConnectionFailure);
        exception.InnerException.ShouldBeSameAs(original);
        exception.Message.ShouldContain(_scriptedEndPoint.ToString(), Case.Sensitive);
        exception.Message.ShouldContain(original.Message, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Dial: a canceled dial throws OperationCanceledException and frees its slot")]
    public async Task ConnectAsync_CanceledDuringDial_ShouldThrowOperationCanceledException()
    {
        // Arrange
        var factory = ScriptedConnectionFactory.Stalled();
        await using var client = CreateClient(factory, _scriptedEndPoint);
        using var cancellation = new CancellationTokenSource();

        // Act
        Task<TestConnection> rent = client.ConnectAsync(cancellation.Token).AsTask();
        await factory.Dialing.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();
        var exception = await Should.ThrowAsync<OperationCanceledException>(rent);

        // The pool holds one connection: a second rent reaches the dial only if the first freed its slot.
        using var second = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await client.ConnectAsync(second.Token));

        // Assert
        exception.ShouldNotBeAssignableTo<DatabaseClientException>();
        exception.CancellationToken.ShouldBe(cancellation.Token);
        factory.Dials.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Dial: a transport failure after the caller canceled is the caller's cancellation")]
    public async Task ConnectAsync_TransportFailsAfterCallerCanceled_ShouldThrowOperationCanceledException()
    {
        // Arrange: the transport tears the socket down on the caller's cancellation and reports
        // the aborted socket instead of a cancellation, as a third-party factory may.
        using var cancellation = new CancellationTokenSource();
        var aborted = new SocketException((int)SocketError.OperationAborted);
        var factory = ScriptedConnectionFactory.Failing(() =>
        {
            cancellation.Cancel();
            return aborted;
        });
        await using var client = CreateClient(factory, _scriptedEndPoint);

        // Act: caught directly, because Should.ThrowAsync reports a canceled task with a new
        // TaskCanceledException, which drops the inner exception.
        OperationCanceledException? exception = null;
        try
        {
            await client.ConnectAsync(cancellation.Token);
        }
        catch (OperationCanceledException caught)
        {
            exception = caught;
        }

        // The pool holds one connection: a second rent reaches the dial only if the first freed its
        // slot. Under a live token the same transport failure is a dial failure.
        var second = await Should.ThrowAsync<TestClientException>(async () =>
            await client.ConnectAsync(ClientTestHarness.Timeout()));

        // Assert
        exception.ShouldNotBeNull();
        exception.CancellationToken.ShouldBe(cancellation.Token);
        exception.InnerException.ShouldBeSameAs(aborted);
        second.Code.ShouldBe(ProtocolErrorCode.ConnectionFailure);
        second.InnerException.ShouldBeSameAs(aborted);
        factory.Dials.ShouldBe(2);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Dial: a connection-string endpoint is named host:port in the message")]
    [InlineData("db.example.com:5740", "db.example.com:5740")]
    [InlineData("localhost", "localhost:5740")]
    [InlineData("[::1]:6000", "[::1]:6000")]
    public async Task ConnectAsync_ConnectionStringEndPoint_ShouldNameHostAndPort(string endpoint, string expected)
    {
        // Arrange: a connection string gives a DnsEndPoint, whose own text is
        // "Unspecified/host:port".
        var settings = DatabaseConnectionSettings.Parse($"Database={ClientTestHarness.DatabaseName};Principal=tester;Endpoint={endpoint};MaxPoolSize=1");
        settings.EndPoint.ShouldBeOfType<DnsEndPoint>();
        await using var client = TestClient.Create(new TestClientOptions
        {
            Settings = settings,
            ConnectionFactory = ScriptedConnectionFactory.Failing(() => new SocketException((int)SocketError.ConnectionRefused)),
            Family = SqlProtocol.Family,
        });

        // Act
        var exception = await Should.ThrowAsync<TestClientException>(async () =>
            await client.ConnectAsync(ClientTestHarness.Timeout()));

        // Assert
        exception.Code.ShouldBe(ProtocolErrorCode.ConnectionFailure);
        exception.Message.ShouldStartWith($"Failed to connect to {expected}: ", Case.Sensitive);
        exception.Message.ShouldNotContain("Unspecified/", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Dial: a TLS handshake timeout is the transport's cancellation and is wrapped")]
    public async Task ConnectAsync_TlsHandshakeTimeout_ShouldThrowConnectionFailure()
    {
        // Arrange: nothing accepts on the in-memory listener, so the TLS handshake never hears back
        // and the TLS layer cancels it at its own timeout while the caller's token stays live.
        await using var listener = new InMemoryConnectionListener();
        IDuplexConnectionFactory factory = listener.CreateFactory().UseTls(new TlsClientOptions
        {
            AuthenticationOptions = { TargetHost = "localhost" },
            HandshakeTimeout = TimeSpan.FromMilliseconds(200),
        });
        await using var client = CreateClient(factory, listener.EndPoint);

        // Act
        var exception = await Should.ThrowAsync<TestClientException>(async () =>
            await client.ConnectAsync(ClientTestHarness.Timeout()));

        // Assert
        exception.Code.ShouldBe(ProtocolErrorCode.ConnectionFailure);
        exception.InnerException.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
        exception.Message.ShouldContain("timed out", Case.Sensitive);
        exception.Message.ShouldContain(listener.EndPoint.ToString()!, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Dial: a TLS alert from the server is wrapped with the TLS failure inside")]
    public async Task ConnectAsync_TlsAlert_ShouldThrowConnectionFailure()
    {
        // Arrange: the server end answers the client hello with a fatal handshake_failure alert.
        await using var listener = new InMemoryConnectionListener();
        IDuplexConnectionFactory factory = listener.CreateFactory().UseTls(new TlsClientOptions
        {
            AuthenticationOptions = { TargetHost = "localhost" },
        });
        await using var client = CreateClient(factory, listener.EndPoint);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = DedicatedTestTask.Run(async () =>
        {
            await using IDuplexConnection accepted = await listener.AcceptAsync(ClientTestHarness.Timeout());
            Stream stream = accepted.AsStream();
            await stream.WriteAsync(new byte[] { 0x15, 0x03, 0x03, 0x00, 0x02, 0x02, 0x28 });
            await stream.FlushAsync();
            await released.Task;
        });

        // Act
        DatabaseClientException exception;
        try
        {
            exception = await Should.ThrowAsync<TestClientException>(async () =>
                await client.ConnectAsync(ClientTestHarness.Timeout()));
        }
        finally
        {
            released.TrySetResult();
        }
        await server;

        // Assert
        exception.Code.ShouldBe(ProtocolErrorCode.ConnectionFailure);
        exception.InnerException.ShouldBeOfType<AuthenticationException>();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Dial: a disposed transport object throws ObjectDisposedException unwrapped")]
    public async Task ConnectAsync_DisposedTransport_ShouldThrowObjectDisposedException()
    {
        // Arrange
        var disposed = new ObjectDisposedException("transport");
        await using var client = CreateClient(ScriptedConnectionFactory.Failing(() => disposed), _scriptedEndPoint);

        // Act
        var exception = await Should.ThrowAsync<ObjectDisposedException>(async () =>
            await client.ConnectAsync(ClientTestHarness.Timeout()));

        // Assert
        exception.ShouldBeSameAs(disposed);
    }

    private static TestClient CreateClient(IDuplexConnectionFactory factory, EndPoint endPoint)
        => TestClient.Create(new TestClientOptions
        {
            Settings = new DatabaseConnectionSettings
            {
                Database = ClientTestHarness.DatabaseName,
                Principal = "tester",
                EndPoint = endPoint,
                MaxPoolSize = 1,
            },
            ConnectionFactory = factory,
            Family = SqlProtocol.Family,
        });
}
