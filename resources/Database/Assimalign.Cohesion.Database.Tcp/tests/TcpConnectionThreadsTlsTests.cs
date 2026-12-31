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
using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Tcp.AotSample;

namespace Assimalign.Cohesion.Database.Tcp.Tests;

/// <summary>
/// Exercises the database endpoint's choice of TCP transport, including the TLS layer that
/// consumes its pipes during authentication and application traffic.
/// </summary>
public sealed class TcpConnectionThreadsTlsTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(15);

    [Fact(DisplayName = "Cohesion Test [Database.Tcp] - A database listener resumes a waiting reader on a connection thread", Timeout = 30000)]
    public async Task Listen_ReadyRead_ShouldRunOnConnectionThread()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var listener = CreateListener();
        await listener.BindAsync(timeout.Token);
        var accepting = listener.AcceptAsync(timeout.Token);
        await using var client = await CreateFactory().ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = await accepting;

        var reader = ReadOnWorkerAsync(server, timeout.Token);
        reader.IsCompleted.ShouldBeFalse();
        await client.Output.WriteAsync(new byte[] { 42 }, timeout.Token);

        (await reader.WaitAsync(timeout.Token)).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Tcp] - TLS over connection threads exchanges requests and detects an idle peer close", Timeout = 30000)]
    public async Task Listen_ThreadedTlsConnections_ShouldRoundTripAndNoticeDisconnect()
    {
        using CancellationTokenSource timeout = new(_timeout);
        using var certificate = TcpTestCertificate.Create();
        var options = new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } };
        await using var listener = CreateListener(options);
        await listener.BindAsync(timeout.Token);
        var accepting = listener.AcceptAsync(timeout.Token);
        var factory = CreateFactory().UseTls(TcpTestCertificate.ClientOptions(certificate));
        await using var client = await factory.ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = await accepting;
        server.Capabilities.Security.ShouldBe(ConnectionSecurity.Tls);
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = server.ConnectionClosed.Register(() => closed.TrySetResult());

        for (byte i = 0; i < 32; i++)
        {
            await client.Output.WriteAsync(new byte[] { i }, timeout.Token);
            var request = await server.Input.ReadAsync(timeout.Token);
            request.Buffer.FirstSpan[0].ShouldBe(i);
            server.Input.AdvanceTo(request.Buffer.End);
            await server.Output.WriteAsync(new byte[] { (byte)(i + 1) }, timeout.Token);
            var response = await client.Input.ReadAsync(timeout.Token);
            response.Buffer.FirstSpan[0].ShouldBe((byte)(i + 1));
            client.Input.AdvanceTo(response.Buffer.End);
        }
        await client.DisposeAsync();

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(1), timeout.Token);
        server.ConnectionClosed.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Tcp] - Aborting TCP ends the TLS handshake with a silent peer", Timeout = 30000)]
    public async Task UpgradeToTlsAsync_AbortDuringHandshake_ShouldReleaseReader()
    {
        using CancellationTokenSource timeout = new(_timeout);
        using var certificate = TcpTestCertificate.Create();
        var options = new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } };
        await using var listener = CreateListener();
        await listener.BindAsync(timeout.Token);
        var accepting = listener.AcceptAsync(timeout.Token);
        await using var silent = await CreateFactory().ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = await accepting;
        var handshake = server.UpgradeToTlsAsync(options, timeout.Token).AsTask();
        handshake.IsCompleted.ShouldBeFalse();

        server.Abort();

        var failure = await Record.ExceptionAsync(() => handshake.WaitAsync(TimeSpan.FromSeconds(1), timeout.Token));
        (failure is IOException or AuthenticationException or ConnectionException).ShouldBeTrue();
        server.State.ShouldBe(ConnectionState.Aborted);
        server.ConnectionClosed.IsCancellationRequested.ShouldBeTrue();
    }

    private static async Task<bool> ReadOnWorkerAsync(IDuplexConnection connection, CancellationToken cancellationToken)
    {
        var read = await connection.Input.ReadAsync(cancellationToken).ConfigureAwait(false);
        connection.Input.AdvanceTo(read.Buffer.End);
        return Thread.CurrentThread.IsBackground && !Thread.CurrentThread.IsThreadPoolThread;
    }

    private static TcpConnectionFactory CreateFactory()
        => TcpConnectionFactory.Create(options => options.UseConnectionThreads = true);

    private static IDuplexConnectionListener CreateListener(TlsServerOptions? tls = null)
    {
        // A database endpoint URI requires a nonzero port.
        using Socket reservation = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reservation.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = new Uri($"cohesion-db://{reservation.LocalEndPoint}");
        var options = new SqlDatabaseServerOptions();
        return (tls is null ? options.Listen(endpoint) : options.Listen(endpoint, tls)).Listener.ShouldNotBeNull();
    }
}
