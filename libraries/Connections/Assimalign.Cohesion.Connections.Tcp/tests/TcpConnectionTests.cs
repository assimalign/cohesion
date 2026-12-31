using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Xunit;

namespace Assimalign.Cohesion.Connections.Tcp.Tests;

public class TcpConnectionTests
{
    private static readonly TimeSpan _testTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteAsync_ClientToServerEcho_ShouldRoundTripPayload(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(_testTimeout);

        await using LoopbackPair pair = await LoopbackPair.CreateAsync(useConnectionThreads, cancellation.Token);

        byte[] payload = [1, 2, 3, 4, 5];

        // Act
        await pair.Client.Output.WriteAsync(payload, cancellation.Token);

        byte[] received = await ReadBytesAsync(pair.Server.Input, payload.Length, cancellation.Token);

        await pair.Server.Output.WriteAsync(received, cancellation.Token);

        byte[] echoed = await ReadBytesAsync(pair.Client.Input, payload.Length, cancellation.Token);

        // Assert
        received.ShouldBe(payload);
        echoed.ShouldBe(payload);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_OnClientOutput_ShouldCompleteServerRead(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(_testTimeout);

        await using LoopbackPair pair = await LoopbackPair.CreateAsync(useConnectionThreads, cancellation.Token);

        byte[] payload = [10, 20, 30];

        await pair.Client.Output.WriteAsync(payload, cancellation.Token);

        byte[] received = await ReadBytesAsync(pair.Server.Input, payload.Length, cancellation.Token);

        // Act
        // Completing the output is the graceful half-close: the client's send loop drains, the
        // socket sends FIN, and the server's read side observes completion.
        pair.Client.Output.Complete();

        ReadResult result = await pair.Server.Input.ReadAsync(cancellation.Token);

        // Assert
        received.ShouldBe(payload);
        result.IsCompleted.ShouldBeTrue();
        result.Buffer.IsEmpty.ShouldBeTrue();

        pair.Server.Input.AdvanceTo(result.Buffer.End);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abort_OnLiveConnection_ShouldSignalConnectionClosedAndAbortedState(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(_testTimeout);

        await using LoopbackPair pair = await LoopbackPair.CreateAsync(useConnectionThreads, cancellation.Token);

        Task connectionClosed = WhenConnectionClosedAsync(pair.Client, cancellation.Token);

        // Act
        pair.Client.Abort();

        // Assert
        pair.Client.State.ShouldBe(ConnectionState.Aborted);

        // The closed signal is raised asynchronously once the pump loops have unwound.
        await connectionClosed;

        pair.Client.ConnectionClosed.IsCancellationRequested.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Direction_OnLoopbackPair_ShouldBeBidirectional(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(_testTimeout);

        // Act
        await using LoopbackPair pair = await LoopbackPair.CreateAsync(useConnectionThreads, cancellation.Token);

        // Assert
        pair.Client.Direction.ShouldBe(ConnectionDirection.Bidirectional);
        pair.Server.Direction.ShouldBe(ConnectionDirection.Bidirectional);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Id_AcrossTwoConnections_ShouldBeUnique(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(_testTimeout);

        // Act
        await using LoopbackPair pair = await LoopbackPair.CreateAsync(useConnectionThreads, cancellation.Token);

        // Assert
        pair.Client.Id.ShouldNotBe(ConnectionId.Empty);
        pair.Server.Id.ShouldNotBe(ConnectionId.Empty);
        pair.Client.Id.ShouldNotBe(pair.Server.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndPoints_OnLoopbackPair_ShouldBePopulatedAndConsistent(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(_testTimeout);

        // Act
        await using LoopbackPair pair = await LoopbackPair.CreateAsync(useConnectionThreads, cancellation.Token);

        // Assert
        pair.Client.LocalEndPoint.ShouldNotBeNull();
        pair.Client.RemoteEndPoint.ShouldNotBeNull();
        pair.Server.LocalEndPoint.ShouldNotBeNull();
        pair.Server.RemoteEndPoint.ShouldNotBeNull();

        pair.Client.LocalEndPoint.ShouldBe(pair.Server.RemoteEndPoint);
        pair.Client.RemoteEndPoint.ShouldBe(pair.Server.LocalEndPoint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_CalledTwice_ShouldBeIdempotent(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(_testTimeout);

        await using LoopbackPair pair = await LoopbackPair.CreateAsync(useConnectionThreads, cancellation.Token);

        // Act
        await pair.Client.DisposeAsync();

        Exception? exception = await Record.ExceptionAsync(async () => await pair.Client.DisposeAsync());

        // Assert
        exception.ShouldBeNull();
        pair.Client.State.ShouldBe(ConnectionState.Closed);
    }

    private static async Task<byte[]> ReadBytesAsync(PipeReader reader, int count, CancellationToken cancellationToken)
    {
        while (true)
        {
            ReadResult result = await reader.ReadAsync(cancellationToken);

            if (result.Buffer.Length >= count)
            {
                byte[] bytes = result.Buffer.Slice(0, count).ToArray();

                reader.AdvanceTo(result.Buffer.GetPosition(count));

                return bytes;
            }

            if (result.IsCompleted)
            {
                throw new InvalidOperationException($"The connection completed before {count} bytes were received.");
            }

            reader.AdvanceTo(result.Buffer.Start, result.Buffer.End);
        }
    }

    private static Task WhenConnectionClosedAsync(IDuplexConnection connection, CancellationToken cancellationToken)
    {
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        connection.ConnectionClosed.Register(() => completion.TrySetResult());
        cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));

        return completion.Task;
    }

    private sealed class LoopbackPair : IAsyncDisposable
    {
        private LoopbackPair(TcpConnectionListener listener, IDuplexConnection client, IDuplexConnection server)
        {
            Listener = listener;
            Client = client;
            Server = server;
        }

        public TcpConnectionListener Listener { get; }

        public IDuplexConnection Client { get; }

        public IDuplexConnection Server { get; }

        public static async Task<LoopbackPair> CreateAsync(bool useConnectionThreads, CancellationToken cancellationToken)
        {
            TcpConnectionListener listener = TcpTestTransport.CreateListener(new IPEndPoint(IPAddress.Loopback, 0), useConnectionThreads);

            try
            {
                await listener.BindAsync(cancellationToken);
                ValueTask<IDuplexConnection> acceptTask = listener.AcceptAsync(cancellationToken);

                TcpConnectionFactory factory = TcpTestTransport.CreateFactory(useConnectionThreads);

                IDuplexConnection client = await factory.ConnectAsync(listener.EndPoint, cancellationToken);
                IDuplexConnection server = await acceptTask;

                return new LoopbackPair(listener, client, server);
            }
            catch
            {
                await listener.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Server.DisposeAsync();
            await Listener.DisposeAsync();
        }
    }
}
