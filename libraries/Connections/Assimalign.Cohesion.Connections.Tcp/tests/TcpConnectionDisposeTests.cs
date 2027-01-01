using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Xunit;

using Assimalign.Cohesion.Connections.Tcp.Internal;

namespace Assimalign.Cohesion.Connections.Tcp.Tests;

/// <summary>
/// Pins the close contract of the TCP driver (#1086): <see cref="IAsyncDisposable.DisposeAsync"/> delivers
/// what the application flushed before the call, cannot hang on a peer that stops reading, and
/// <see cref="IConnection.Abort(Exception?)"/> still discards what has not been sent.
/// </summary>
public class TcpConnectionDisposeTests
{
    // A maximal default HTTP/2 frame: a 16,384-byte payload behind its 9-byte header.
    private const int FrameSize = 16_393;
    private const int Iterations = 500;

    private const int writeChunkSize = 64 * 1024;
    private const int maxFillBytes = 256 * 1024 * 1024;
    private const int stallWindowMilliseconds = 500;

    private static readonly TimeSpan _closeTimeout = TimeSpan.FromMilliseconds(250);

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - DisposeAsync: Should deliver every flushed byte, then end of stream")]
    [InlineData(false, 1, false)]
    [InlineData(false, 1, true)]
    [InlineData(false, FrameSize, false)]
    [InlineData(false, FrameSize, true)]
    [InlineData(false, 64 * 1024, false)]
    [InlineData(false, 64 * 1024, true)]
    [InlineData(true, 1, false)]
    [InlineData(true, 1, true)]
    [InlineData(true, FrameSize, false)]
    [InlineData(true, FrameSize, true)]
    [InlineData(true, 64 * 1024, false)]
    [InlineData(true, 64 * 1024, true)]
    public async Task DisposeAsync_ImmediatelyAfterFlush_ShouldDeliverEveryByteThenEndOfStream(bool unixDomainSocket, int size, bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(120));
        string? path = unixDomainSocket ? UnixSocketPath.Create() : null;
        EndPoint endPoint = path is null ? new IPEndPoint(IPAddress.Loopback, 0) : new UnixDomainSocketEndPoint(path);
        byte[] payload = CreatePayload(size);
        int failures = 0;
        string? firstFailure = null;

        try
        {
            await using TcpConnectionListener listener = TcpTestTransport.CreateListener(endPoint, useConnectionThreads);
            await listener.BindAsync(cancellation.Token);

            // Act
            for (int iteration = 0; iteration < Iterations; iteration++)
            {
                ValueTask<IDuplexConnection> accepting = listener.AcceptAsync(cancellation.Token);
                using Socket peer = CreateSocket(listener.EndPoint!);
                await peer.ConnectAsync(listener.EndPoint!, cancellation.Token);
                IDuplexConnection server = await accepting;
                Task<byte[]> reading = ReceiveToEndAsync(peer, cancellation.Token);

                // The server returns from the flush and disposes at once: nothing waits for the send loop.
                await server.Output.WriteAsync(payload, cancellation.Token);
                await server.DisposeAsync();

                string? failure = await DescribeFailureAsync(reading, payload, server.State);
                if (failure is not null)
                {
                    failures++;
                    firstFailure ??= $"iteration {iteration}: {failure}";
                }
            }
        }
        finally
        {
            if (path is not null && File.Exists(path))
            {
                File.Delete(path);
            }
        }

        // Assert
        failures.ShouldBe(0, firstFailure);
    }

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - DisposeAsync: Should abort within the close timeout when the peer never reads")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_WhenPeerNeverReads_ShouldAbortWithinCloseTimeout(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(30));
        await using RawLoopback loopback = await RawLoopback.CreateAsync(useConnectionThreads, cancellation.Token);
        (_, Task<FlushResult> pendingFlush) = await FillUntilSendStallsAsync(loopback.Connection.Output, cancellation.Token);

        try
        {
            // Act
            Stopwatch elapsed = Stopwatch.StartNew();
            await loopback.Connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), cancellation.Token);
            elapsed.Stop();

            // Assert
            loopback.Connection.State.ShouldBe(ConnectionState.Aborted);
            loopback.Connection.ConnectionClosed.IsCancellationRequested.ShouldBeTrue();
            elapsed.Elapsed.ShouldBeGreaterThanOrEqualTo(_closeTimeout - TimeSpan.FromMilliseconds(50));
            elapsed.Elapsed.ShouldBeLessThan(_closeTimeout + TimeSpan.FromSeconds(5));
        }
        finally
        {
            await ObservePendingFlushAsync(pendingFlush, cancellation.Token);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - Abort: Should discard unsent output and signal ConnectionClosed when the send loop stalls")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abort_WhenSendLoopStalls_ShouldDiscardUnsentOutputAndSignalConnectionClosed(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(30));
        await using RawLoopback loopback = await RawLoopback.CreateAsync(useConnectionThreads, cancellation.Token);
        PipeWriter output = loopback.Connection.Output;
        (int bytesWrittenBeforeExtraChunk, Task<FlushResult> stalledFlush) = await FillUntilSendStallsAsync(output, cancellation.Token);
        output.CancelPendingFlush();
        await stalledFlush;

        // The blocked send leaves this extra chunk unread in the pipe, so abort must discard it.
        Task<FlushResult> pendingFlush = output.WriteAsync(new byte[writeChunkSize], cancellation.Token).AsTask();

        try
        {
            // Act
            loopback.Connection.Abort();
            long received = await CountToEndAsync(loopback.Peer, cancellation.Token);

            // Assert
            loopback.Connection.State.ShouldBe(ConnectionState.Aborted);
            loopback.Connection.ConnectionClosed.IsCancellationRequested.ShouldBeTrue();
            received.ShouldBeLessThanOrEqualTo(bytesWrittenBeforeExtraChunk);
        }
        finally
        {
            await ObservePendingFlushAsync(stalledFlush, cancellation.Token);
            await ObservePendingFlushAsync(pendingFlush, cancellation.Token);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - Complete: Should close gracefully, not abort, once the output drains")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_OnOutput_ShouldMoveToClosingOnceDrained(bool useConnectionThreads)
    {
        // Arrange
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(10));
        await using RawLoopback loopback = await RawLoopback.CreateAsync(useConnectionThreads, cancellation.Token);
        byte[] payload = CreatePayload(FrameSize);
        Task<byte[]> reading = ReceiveToEndAsync(loopback.Peer, cancellation.Token);

        // Act
        await loopback.Connection.Output.WriteAsync(payload, cancellation.Token);
        await loopback.Connection.Output.CompleteAsync();
        byte[] received = await reading;
        while (loopback.Connection.State == ConnectionState.Open)
        {
            await Task.Delay(1, cancellation.Token);
        }

        ConnectionState drained = loopback.Connection.State;
        await loopback.Connection.DisposeAsync();

        // Assert
        received.ShouldBe(payload);
        drained.ShouldBe(ConnectionState.Closing);
        loopback.Connection.State.ShouldBe(ConnectionState.Closed);
    }

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - A full socket releases the pool caller and resumes when the peer reads", Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlushAsync_FullSocket_ShouldReturnPendingAndResumeOnDrain(bool isClient)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        await using var pair = await RawLoopback.CreateAsync(true, timeout.Token, isClient);
        var output = pair.Connection.Output;

        // The producer has to return a pending task before the test starts reading on the other end.
        var (written, pending) = await Task.Run(() => FillUntilSendStallsAsync(output, timeout.Token), timeout.Token)
            .WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
        pending.IsCompleted.ShouldBeFalse();
        Task<long> received = CountToEndAsync(pair.Peer, timeout.Token);
        var flushed = await pending.WaitAsync(timeout.Token);
        await output.CompleteAsync();

        flushed.IsCanceled.ShouldBeFalse();
        (await received).ShouldBe((long)written);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - Concurrent aborts end a pending flush to a stalled peer", Timeout = 30000)]
    public async Task Abort_DuringPendingFlush_ShouldReleaseWriter()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        for (int i = 0; i < 8; i++)
        {
            await using var pair = await RawLoopback.CreateAsync(true, timeout.Token, isClient: i % 2 == 0);
            var (_, pending) = await FillUntilSendStallsAsync(pair.Connection.Output, timeout.Token);

            await TcpTestTransport.AbortTogetherAsync(pair.Connection, timeout.Token);

            await ObservePendingFlushAsync(pending, timeout.Token);
            pending.IsCompleted.ShouldBeTrue();
            pair.Connection.State.ShouldBe(ConnectionState.Aborted);
        }
    }

    // Windows completes a send in full while the socket is under its SO_SNDBUF quota, so one large write won't stall.
    // Feed 64 KiB chunks so a flush that stays pending at the write threshold shows the send loop has
    // stopped taking bytes while blocked on a send to a peer that never reads.
    private static async Task<(int BytesWritten, Task<FlushResult> PendingFlush)> FillUntilSendStallsAsync(
        PipeWriter output, CancellationToken cancellationToken = default)
    {
        byte[] chunk = new byte[writeChunkSize];
        int bytesWritten = 0;
        while (true)
        {
            bytesWritten.ShouldBeLessThan(maxFillBytes, "The send loop never stalled after writing 256 MiB.");
            Task<FlushResult> flush = output.WriteAsync(chunk, cancellationToken).AsTask();
            bytesWritten += chunk.Length;

            if (await Task.WhenAny(flush, Task.Delay(stallWindowMilliseconds, cancellationToken)) != flush && !flush.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (bytesWritten, flush);
            }

            await flush;
        }
    }

    private static async Task ObservePendingFlushAsync(Task<FlushResult> flush, CancellationToken cancellationToken = default)
    {
        // Closing the socket can fault the flush. Observe that fault even if it arrives after the wait ends.
        Task observation = flush.ContinueWith(static completed => { _ = completed.Exception; },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await Task.WhenAny(observation, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
    }

    private static byte[] CreatePayload(int size)
    {
        byte[] payload = new byte[size];
        for (int index = 0; index < payload.Length; index++)
        {
            payload[index] = (byte)(index % 251);
        }

        return payload;
    }

    private static Socket CreateSocket(EndPoint endPoint)
    {
        return endPoint is UnixDomainSocketEndPoint
            ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
            : new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
    }

    private static async Task<string?> DescribeFailureAsync(Task<byte[]> reading, byte[] expected, ConnectionState state)
    {
        byte[] received;
        try
        {
            received = await reading;
        }
        catch (SocketException exception)
        {
            return $"the peer's read failed with {exception.SocketErrorCode}";
        }

        if (received.Length != expected.Length)
        {
            return $"the peer read {received.Length} of {expected.Length} bytes before the end of stream";
        }

        if (!received.AsSpan().SequenceEqual(expected))
        {
            return "the peer read the right number of bytes, but not the bytes written";
        }

        return state == ConnectionState.Closed ? null : $"the connection ended {state}, not Closed";
    }

    // On Windows AF_UNIX, an overlapped receive can stay pending at EOF after all bytes arrive.
    // Poll reports the socket readable with zero bytes available, so use a synchronous receive once ready.
    private static Task<byte[]> ReceiveToEndAsync(Socket socket, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            using MemoryStream received = new();
            byte[] buffer = new byte[16 * 1024];
            while (true)
            {
                bool readable = socket.Poll(TimeSpan.FromMilliseconds(100), SelectMode.SelectRead);
                cancellationToken.ThrowIfCancellationRequested();
                if (!readable)
                {
                    continue;
                }

                int count = socket.Receive(buffer);
                if (count == 0)
                {
                    return received.ToArray();
                }

                received.Write(buffer, 0, count);
            }
        }, cancellationToken);
    }

    private static async Task<long> CountToEndAsync(Socket socket, CancellationToken cancellationToken)
    {
        long total = 0;
        byte[] buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                int count = await socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
                if (count == 0)
                {
                    return total;
                }

                total += count;
            }
        }
        catch (SocketException)
        {
            // A reset ends the stream as surely as a FIN; what arrived before it is what counts.
            return total;
        }
    }

    /// <summary>
    /// A driver connection over an accepted loopback socket and the raw client socket at its other end.
    /// A short close timeout bounds draining. The 64 KiB write threshold and small socket buffers
    /// let a pending application flush show when the send loop stalls on a peer that never reads.
    /// </summary>
    private sealed class RawLoopback : IAsyncDisposable
    {
        private RawLoopback(IDuplexConnection connection, Socket peer)
        {
            Connection = connection;
            Peer = peer;
        }

        public IDuplexConnection Connection { get; }

        public Socket Peer { get; }

        public static async Task<RawLoopback> CreateAsync(bool useConnectionThreads, CancellationToken cancellationToken, bool isClient = false)
        {
            using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);

            Socket peer = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                ReceiveBufferSize = 4096
            };

            try
            {
                await peer.ConnectAsync(listener.LocalEndPoint!, cancellationToken);
                Socket accepted = await listener.AcceptAsync(cancellationToken);
                accepted.SendBufferSize = 4096;

                if (useConnectionThreads)
                {
                    return new RawLoopback(new ThreadedTcpConnection(accepted, isClient, null, default, _closeTimeout), peer);
                }

                SocketPipeOptionsContext pipeOptions = SocketPipeOptionsFactory.CreateSocketPipeOptions(
                    maxReadBufferSize: null,
                    maxWriteBufferSize: writeChunkSize,
                    unsafePreferInLineScheduling: false);
                TcpConnectionSettings settings = new()
                {
                    PipeOptions = pipeOptions,
                    CloseTimeout = _closeTimeout
                };

                return new RawLoopback(new TcpConnection(accepted, settings, default, pipeOptions), peer);
            }
            catch
            {
                peer.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
            Peer.Dispose();
        }
    }
}
