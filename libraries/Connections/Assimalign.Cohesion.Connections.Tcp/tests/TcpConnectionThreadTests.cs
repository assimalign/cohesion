using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp.Internal;
using Assimalign.Cohesion.Connections.Tcp.Tests.TestObjects;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Connections.Tcp.Tests;

/// <summary>
/// The worker limit is process-wide. Run these tests in isolation like the driver's counter tests.
/// </summary>
[Collection(nameof(EventSourceCollection))]
public sealed class TcpConnectionThreadTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(15);

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A busy session stays on a bounded stack and keeps the reader's execution context", Timeout = 30000)]
    public async Task ReadAsync_TwoThousandRequests_ShouldReuseWorkersAndStack()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        const int requests = 2000;
        AsyncLocal<string> context = new();
        HashSet<int> threads = [];
        List<int> depths = [];

        async Task ServeAsync(CancellationToken cancellationToken)
        {
            context.Value = "reader";
            byte[] answer = new byte[1];
            for (int i = 0; i < requests; i++)
            {
                var read = await peers.Server.Input.ReadAsync(cancellationToken).ConfigureAwait(false);
                threads.Add(Environment.CurrentManagedThreadId);
                if (i % 100 == 0 || i == requests - 1)
                {
                    context.Value.ShouldBe("reader");
                    Thread.CurrentThread.IsBackground.ShouldBeTrue();
                    Thread.CurrentThread.IsThreadPoolThread.ShouldBeFalse();
                    Thread.CurrentThread.Name.ShouldNotBeNullOrEmpty();
                    depths.Add(new StackTrace(false).FrameCount);
                }

                answer[0] = read.Buffer.FirstSpan[0];
                peers.Server.Input.AdvanceTo(read.Buffer.End);
                await peers.Server.Output.WriteAsync(answer, cancellationToken).ConfigureAwait(false);
            }
        }

        var serving = ServeAsync(timeout.Token);
        context.Value = "caller";
        byte[] request = new byte[1];
        for (int i = 0; i < requests; i++)
        {
            request[0] = (byte)i;
            await peers.Client.Output.WriteAsync(request, timeout.Token);
            var reply = peers.Client.Input.ReadAsync(timeout.Token).AsTask();
            if (await Task.WhenAny(reply, serving) == serving)
            {
                await serving;
            }
            var read = await reply;
            read.Buffer.FirstSpan[0].ShouldBe(request[0]);
            peers.Client.Input.AdvanceTo(read.Buffer.End);
        }

        await serving.WaitAsync(timeout.Token);
        threads.Count.ShouldBeLessThanOrEqualTo(4);
        (depths.Max() - depths.Min()).ShouldBeLessThan(20);
        context.Value.ShouldBe("caller");
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - Under load repeated handoffs defer work without losing the poller", Timeout = 30000)]
    public async Task ReadAsync_RepeatedHandoffs_ShouldKeepPollingAndRecoverInlineDelivery()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        int limit = ThreadedTcpConnection.ThreadLimit;
        bool[] onPool = new bool[16];
        byte[] answer = [42];

        async Task<bool> ServeAsync(ThreadedTcpConnection server)
        {
            bool keepsWorker = true;
            for (int i = 0; i < onPool.Length; i++)
            {
                var read = await server.Input.ReadAsync(timeout.Token).ConfigureAwait(false);
                server.Input.AdvanceTo(read.Buffer.End);
                onPool[i] = Thread.CurrentThread.IsThreadPoolThread;
                keepsWorker &= server.HasWorker;
                if (i < 2) { await Task.Yield(); }
                await server.Output.WriteAsync(answer, timeout.Token).ConfigureAwait(false);
            }

            return keepsWorker;
        }

        try
        {
            // Act: a worker parks when nothing arrives for 100 ms. A busy machine can need that long
            // for one request, and then a new connection repeats the run.
            ThreadedTcpConnection.ThreadLimit = 1;
            bool keptWorker;
            do
            {
                await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
                var server = ServeAsync(peers.Server);
                for (int i = 0; i < onPool.Length; i++)
                {
                    await peers.Client.Output.WriteAsync(answer, timeout.Token);
                    (await peers.Client.Input.ReadExactlyAsync(1, timeout.Token))[0].ShouldBe(answer[0]);
                }

                keptWorker = await server.WaitAsync(timeout.Token);
            }
            while (!keptWorker);

            // Assert
            onPool[0].ShouldBeFalse();
            onPool[2].ShouldBeTrue();
            onPool[^1].ShouldBeFalse();
        }
        finally { ThreadedTcpConnection.ThreadLimit = limit; }
    }

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - Sessions that resume elsewhere continue on the pool once workers outnumber processors", Timeout = 30000)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task ReadAsync_RepeatedHandoffsOfManySessions_ShouldDeferAboveProcessorCount(int beyond, bool expected)
    {
        // Arrange: the pool writes every answer, so each further read follows a handoff.
        using CancellationTokenSource timeout = new(_timeout);
        await WaitForFreeWorkersAsync(timeout.Token);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(Environment.ProcessorCount + beyond, timeout.Token);
        int deferred = 0;

        async Task ServeAsync(ThreadedTcpConnection server)
        {
            byte value;
            do
            {
                var pending = server.Input.ReadAsync(timeout.Token);
                bool waits = !pending.IsCompleted;
                var read = await pending.ConfigureAwait(false);
                if (waits && server.HasWorker && Thread.CurrentThread.IsThreadPoolThread)
                {
                    Interlocked.Increment(ref deferred);
                }

                value = read.Buffer.FirstSpan[0];
                server.Input.AdvanceTo(read.Buffer.End);
                await Task.Yield();
                await server.Output.WriteAsync(new byte[] { value }, timeout.Token).ConfigureAwait(false);
            }
            while (value != 0);
        }

        async Task AskAsync(ThreadedTcpConnection client, byte value)
        {
            await client.Output.WriteAsync(new byte[] { value }, timeout.Token).ConfigureAwait(false);
            (await client.Input.ReadExactlyAsync(1, timeout.Token).ConfigureAwait(false))[0].ShouldBe(value);
        }

        var sessions = peers.Servers.Select(ServeAsync).ToArray();
        bool allDeferred = false;

        // Act: a slow round lets workers park, so wait for one in which every session has its worker.
        for (int round = 0; round < 50 || (expected && !allDeferred); round++)
        {
            Volatile.Write(ref deferred, 0);
            await Task.WhenAll(peers.Clients.Select(client => AskAsync(client, 1)));
            allDeferred |= Volatile.Read(ref deferred) == sessions.Length;
        }

        await Task.WhenAll(peers.Clients.Select(client => AskAsync(client, 0)));
        await Task.WhenAll(sessions).WaitAsync(timeout.Token);

        // Assert
        allDeferred.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - Idle sessions return workers and buffers and still answer", Timeout = 60000)]
    public async Task ReadAsync_AfterFiveHundredConnectionsPark_ShouldResumeEveryReader()
    {
        const int count = 500;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
        int limit = ThreadedTcpConnection.ThreadLimit;
        try
        {
            // Exercise the fallback with a small worker budget even on the initial burst.
            ThreadedTcpConnection.ThreadLimit = 8;
            await using var peers = await ThreadedTcpPeers.ConnectAsync(count, timeout.Token);
            var sessions = peers.Servers.Select(server => EchoAsync(server, 2, timeout.Token)).ToArray();
            peers.Servers.ShouldAllBe(server => !server.HasWorker && !server.HasBuffer);
            await ExchangeAsync(peers, 1, timeout.Token);
            await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);

            peers.Servers.ShouldAllBe(server => !server.HasWorker && !server.HasBuffer);
            peers.Clients.ShouldAllBe(client => !client.HasWorker && !client.HasBuffer);
            await ExchangeAsync(peers, 2, timeout.Token);
            await Task.WhenAll(sessions).WaitAsync(timeout.Token);
        }
        finally
        {
            ThreadedTcpConnection.ThreadLimit = limit;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - The pool serves excess connections while the only worker is occupied", Timeout = 30000)]
    public async Task ReadAsync_AboveWorkerLimit_ShouldMakeProgressOnPool()
    {
        using CancellationTokenSource timeout = new(_timeout);
        int limit = ThreadedTcpConnection.ThreadLimit;
        try
        {
            ThreadedTcpConnection.ThreadLimit = 1;
            await using var peers = await ThreadedTcpPeers.ConnectAsync(9, timeout.Token);
            using ManualResetEventSlim release = new();
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task occupied = HoldWorkerAsync(peers.Server, entered, release, timeout.Token);
            try
            {
                await peers.Client.Output.WriteAsync(new byte[] { 1 }, timeout.Token);
                await entered.Task.WaitAsync(timeout.Token);
                var sessions = peers.Servers.Skip(1).Select(server => EchoAsync(server, 3, timeout.Token)).ToArray();

                for (byte round = 1; round <= 3; round++)
                {
                    await ExchangeAsync(peers, round, timeout.Token, start: 1);
                }

                var usedPool = await Task.WhenAll(sessions).WaitAsync(timeout.Token);
                usedPool.ShouldAllBe(value => value);
            }
            finally
            {
                release.Set();
                await occupied.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            ThreadedTcpConnection.ThreadLimit = limit;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - A peer closing during a statement is detected without another read", Timeout = 30000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ConnectionClosed_WhileWorkerIsBusy_ShouldNoticeEndAndPreserveUnreadBytes(bool reset, bool unread)
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var listener = TcpTestTransport.CreateListener(new IPEndPoint(IPAddress.Loopback, 0), true);
        await listener.BindAsync(timeout.Token);
        using Socket peer = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await peer.ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = await listener.AcceptAsync(timeout.Token);
        using ManualResetEventSlim release = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = server.ConnectionClosed.Register(() => closed.TrySetResult());
        var occupied = HoldWorkerAsync(server, entered, release, timeout.Token);
        byte[] pending = [2, 3, 4];
        try
        {
            peer.Send(new byte[] { 1 }).ShouldBe(1);
            await entered.Task.WaitAsync(timeout.Token);
            if (unread)
            {
                peer.Send(pending).ShouldBe(pending.Length);
            }
            if (reset)
            {
                peer.LingerState = new LingerOption(true, 0);
                peer.Dispose();
            }
            else
            {
                peer.Shutdown(SocketShutdown.Send);
            }

            await closed.Task.WaitAsync(TimeSpan.FromSeconds(1), timeout.Token);
            occupied.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.Set();
            await occupied.WaitAsync(timeout.Token);
        }

        if (unread)
        {
            (await server.Input.ReadToEndAsync(timeout.Token)).ShouldBe(pending);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A throwing read callback leaves the worker usable", Timeout = 30000)]
    public async Task ReadAsync_ContinuationThrows_ShouldServeNextConnection()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(2, timeout.Token);
        TaskCompletionSource<Thread> ran = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = peers.Server.ConnectionClosed.Register(() => closed.TrySetResult());
        // This test deliberately registers outside the test runner's synchronization context.
#pragma warning disable xUnit1030
        var pending = peers.Server.Input.ReadAsync(timeout.Token).ConfigureAwait(false).GetAwaiter();
#pragma warning restore xUnit1030
        pending.UnsafeOnCompleted(() =>
        {
            var result = pending.GetResult();
            peers.Server.Input.AdvanceTo(result.Buffer.End);
            Thread.CurrentThread.Name = "throwing reader";
            ran.TrySetResult(Thread.CurrentThread);
            // Throw from the continuation itself, outside any async method's exception handling.
            throw new InvalidOperationException();
        });

        await peers.Client.Output.WriteAsync(new byte[] { 1 }, timeout.Token);
        var firstWorker = await ran.Task.WaitAsync(timeout.Token);
        firstWorker.IsThreadPoolThread.ShouldBeFalse();
        await closed.Task.WaitAsync(timeout.Token);
        peers.Server.State.ShouldBe(ConnectionState.Aborted);
        // The worker resets its name on return to the LIFO free list.
        while (firstWorker.Name == "throwing reader")
        {
            await Task.Delay(5, timeout.Token);
        }
        var echo = EchoAsync(peers.Servers[1], 1, timeout.Token);
        await ExchangeAsync(peers, 2, timeout.Token, start: 1);

        (await echo.WaitAsync(timeout.Token)).ShouldBeFalse();
        firstWorker.IsAlive.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A reader that stops leaves only its bounded unread data", Timeout = 30000)]
    public async Task ReadAsync_ReaderStops_ShouldReleaseWorkerAtReadLimit()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var listener = new TcpConnectionListener(new TcpConnectionListenerOptions
        {
            EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            UseConnectionThreads = true,
            MaxReadBufferSize = 8
        });
        await listener.BindAsync(timeout.Token);
        await using var client = await TcpTestTransport.CreateFactory(true).ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = (ThreadedTcpConnection)await listener.AcceptAsync(timeout.Token);
        var first = server.Input.ReadAsync(timeout.Token);
        await client.Output.WriteAsync(new byte[] { 1 }, timeout.Token);
        server.Input.AdvanceTo((await first).Buffer.End);

        await client.Output.WriteAsync(new byte[64], timeout.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(500), timeout.Token);

        server.HasWorker.ShouldBeFalse();
        server.HasBuffer.ShouldBeTrue();
        server.Socket.Available.ShouldBeGreaterThanOrEqualTo(56);
        server.ConnectionClosed.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A reader that ends at its limit closes the connection", Timeout = 30000)]
    public async Task Complete_ReaderAtReadLimit_ShouldCloseConnection()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        await using var listener = new TcpConnectionListener(new TcpConnectionListenerOptions
        {
            EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            UseConnectionThreads = true,
            MaxReadBufferSize = 8
        });
        await listener.BindAsync(timeout.Token);
        await using var client = await TcpTestTransport.CreateFactory(true).ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = (ThreadedTcpConnection)await listener.AcceptAsync(timeout.Token);
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = server.ConnectionClosed.Register(() => closed.TrySetResult());
        await client.Output.WriteAsync(new byte[64], timeout.Token);
        while (!server.HasBuffer)
        {
            await Task.Delay(5, timeout.Token);
        }

        // Act
        server.Input.Complete();

        // Assert
        await closed.Task.WaitAsync(timeout.Token);
        server.State.ShouldBe(ConnectionState.Aborted);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - The pool runs a request after a pause and a worker the ones that follow it", Timeout = 30000)]
    public async Task ReadAsync_RequestAfterPause_ShouldUsePoolUntilRequestsFollow()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);

        async Task AnswerAsync()
        {
            while (true)
            {
                var read = await peers.Server.Input.ReadAsync(timeout.Token).ConfigureAwait(false);
                if (read.IsCompleted)
                {
                    return;
                }

                peers.Server.Input.AdvanceTo(read.Buffer.End);
                byte[] answer = [Thread.CurrentThread.IsThreadPoolThread ? (byte)1 : (byte)0];
                await peers.Server.Output.WriteAsync(answer, timeout.Token).ConfigureAwait(false);
            }
        }

        async Task<bool> AskAsync()
        {
            await peers.Client.Output.WriteAsync(new byte[] { 1 }, timeout.Token);
            return (await peers.Client.Input.ReadExactlyAsync(1, timeout.Token))[0] == 1;
        }

        Task session = AnswerAsync();
        (await AskAsync()).ShouldBeFalse();

        // Act
        // The worker leaves when the pause is long enough.
        while (peers.Server.HasWorker)
        {
            await Task.Delay(10, timeout.Token);
        }

        // Assert
        (await AskAsync()).ShouldBeTrue();
        while (await AskAsync()) { }
        await peers.Client.DisposeAsync();
        await session.WaitAsync(timeout.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A round that finds nothing to receive leaves no buffer behind", Timeout = 30000)]
    public async Task Readable_NothingToReceive_ShouldReturnBuffer()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        var echo = EchoAsync(peers.Server, 2, timeout.Token);
        await ExchangeAsync(peers, 0, timeout.Token);
        while (peers.Server.HasWorker)
        {
            await Task.Delay(10, timeout.Token);
        }

        // Act
        // The worker can receive the bytes that the watcher's last wait has reported.
        peers.Server.Readable();
        bool rented = peers.Server.HasBuffer;

        // Assert
        rented.ShouldBeTrue();
        while (peers.Server.HasBuffer)
        {
            await Task.Delay(10, timeout.Token);
        }

        await ExchangeAsync(peers, 1, timeout.Token);
        await echo.WaitAsync(timeout.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A worker that leaves a quiet connection wakes the watcher", Timeout = 30000)]
    public async Task ReadAsync_PauseWithoutRegularRounds_ShouldReceiveNextRequest()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        using WatcherRoundsOff rounds = new();
        await using var listener = TcpTestTransport.CreateListener(new IPEndPoint(IPAddress.Loopback, 0), true);
        await listener.BindAsync(timeout.Token);
        using Socket peer = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await peer.ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = (ThreadedTcpConnection)await listener.AcceptAsync(timeout.Token);
        var echo = EchoAsync(server, 2, timeout.Token);
        byte[] answer = new byte[1];
        await peer.SendAsync(new byte[] { 1 }, timeout.Token);
        (await peer.ReceiveAsync(answer, timeout.Token)).ShouldBe(1);
        while (server.HasWorker)
        {
            await Task.Delay(10, timeout.Token);
        }

        // Act
        await peer.SendAsync(new byte[] { 2 }, timeout.Token);

        // Assert
        (await peer.ReceiveAsync(answer, timeout.Token)).ShouldBe(1);
        answer[0].ShouldBe((byte)2);
        await echo.WaitAsync(timeout.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A full read buffer receives again when half of it is free", Timeout = 30000)]
    public async Task AdvanceTo_FullBufferReadInSmallPieces_ShouldResumeAtHalf()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        using EventSourceRecorder recorder = new(TcpConnectionEventSource.Log, EventLevel.Verbose);
        await using var listener = new TcpConnectionListener(new TcpConnectionListenerOptions
        {
            EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            UseConnectionThreads = true,
            MaxReadBufferSize = 8
        });
        await listener.BindAsync(timeout.Token);
        using Socket peer = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await peer.ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = await listener.AcceptAsync(timeout.Token);
        await peer.SendAsync(new byte[64], timeout.Token);
        while (Count("ConnectionPaused") == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), timeout.Token);
        }

        // Act
        server.Input.TryRead(out ReadResult full).ShouldBeTrue();
        server.Input.AdvanceTo(full.Buffer.GetPosition(3));
        int early = Count("ConnectionResumed");
        server.Input.TryRead(out ReadResult rest).ShouldBeTrue();
        server.Input.AdvanceTo(rest.Buffer.GetPosition(1));

        // Assert
        full.Buffer.Length.ShouldBe(8);
        rest.Buffer.Length.ShouldBe(5);
        early.ShouldBe(0);
        Count("ConnectionResumed").ShouldBe(1);

        int Count(string name) => recorder.Events.Count(
            item => item.EventName == name && Equals(item.Payload![0], server.Id.ToString()));
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A reader with room in its full buffer wakes the watcher", Timeout = 30000)]
    public async Task AdvanceTo_FullBufferWithoutRegularRounds_ShouldReceiveRest()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        using WatcherRoundsOff rounds = new();
        await using var listener = new TcpConnectionListener(new TcpConnectionListenerOptions
        {
            EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            UseConnectionThreads = true,
            MaxReadBufferSize = 8
        });
        await listener.BindAsync(timeout.Token);
        using Socket peer = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await peer.ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = (ThreadedTcpConnection)await listener.AcceptAsync(timeout.Token);
        byte[] sent = new byte[64];
        Random.Shared.NextBytes(sent);
        await peer.SendAsync(sent, timeout.Token);
        while (!server.HasBuffer)
        {
            await Task.Delay(5, timeout.Token);
        }

        // Act
        byte[] received = await server.Input.ReadExactlyAsync(sent.Length, timeout.Token);

        // Assert
        received.ShouldBe(sent);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - Output that a full socket refuses wakes the watcher", Timeout = 30000)]
    public async Task WriteAsync_FullSocketWithoutRegularRounds_ShouldSendRest()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        using WatcherRoundsOff rounds = new();
        await using var listener = TcpTestTransport.CreateListener(new IPEndPoint(IPAddress.Loopback, 0), true);
        await listener.BindAsync(timeout.Token);
        using Socket peer = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await peer.ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = await listener.AcceptAsync(timeout.Token);
        byte[] data = new byte[64 * 1024];
        long sent = 0;
        ValueTask<FlushResult> flush;
        do
        {
            flush = server.Output.WriteAsync(data, timeout.Token);
            sent += data.Length;
        }
        while (flush.IsCompleted);

        // Act
        while (sent != 0)
        {
            sent -= await peer.ReceiveAsync(data, timeout.Token);
        }

        // Assert
        (await flush).IsCanceled.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - The pool answers while the system refuses another thread", Timeout = 30000)]
    public async Task ReadAsync_WorkerThreadRefused_ShouldAnswerOnPoolAndRecover()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        using ManualResetEventSlim release = new();
        List<ThreadedTcpPeers> opened = [];
        List<Task> sessions = [];
        var start = ConnectionThread.Start;
        int limit = ThreadedTcpConnection.ThreadLimit;
        int refused = 0;

        // The first request of a new connection. Its answer tells whether the pool ran the session.
        async Task<bool> AskAsync()
        {
            var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
            opened.Add(peers);
            sessions.Add(AnswerAndHoldAsync(peers.Server, release, timeout.Token));
            await peers.Client.Output.WriteAsync(new byte[] { 1 }, timeout.Token);
            return (await peers.Client.Input.ReadExactlyAsync(1, timeout.Token))[0] == 1;
        }

        try
        {
            ThreadedTcpConnection.ThreadLimit = int.MaxValue;
            ConnectionThread.Start = thread =>
            {
                if (thread.Name == SocketWatcher.ThreadName)
                {
                    start(thread);
                    return;
                }

                Interlocked.Increment(ref refused);
                throw new OutOfMemoryException();
            };

            // Act
            // Free workers of earlier connections serve first. Each is held, so a request soon needs a new thread.
            while (!await AskAsync()) { }

            // Assert
            refused.ShouldBe(1);
            for (int i = 0; i < 8; i++)
            {
                (await AskAsync()).ShouldBeTrue();
            }

            refused.ShouldBeLessThan(8, "A refused thread is not asked for again with each request.");
            ConnectionThread.Start = start;
            while (await AskAsync())
            {
                await Task.Delay(100, timeout.Token);
            }

            release.Set();
            await Task.WhenAll(sessions).WaitAsync(timeout.Token);
        }
        finally
        {
            ConnectionThread.Start = start;
            ThreadedTcpConnection.ThreadLimit = limit;
            release.Set();
            foreach (var peers in opened)
            {
                await peers.DisposeAsync();
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - Connections share the watchers while the system refuses another one", Timeout = 30000)]
    public async Task ConnectAsync_WatcherThreadRefused_ShouldShareExistingWatchers()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        List<ThreadedTcpPeers> opened = [await ThreadedTcpPeers.ConnectAsync(1, timeout.Token)];
        var start = ConnectionThread.Start;
        int refused = 0;
        try
        {
            ConnectionThread.Start = thread =>
            {
                if (thread.Name == SocketWatcher.ThreadName)
                {
                    Interlocked.Increment(ref refused);
                    throw new OutOfMemoryException();
                }

                start(thread);
            };

            // Act
            while (refused == 0)
            {
                opened.Add(await ThreadedTcpPeers.ConnectAsync(1, timeout.Token));
            }

            opened.Add(await ThreadedTcpPeers.ConnectAsync(20, timeout.Token));

            // Assert
            foreach (var peers in opened)
            {
                var sessions = peers.Servers.Select(server => EchoAsync(server, 2, timeout.Token)).ToArray();
                await ExchangeAsync(peers, 1, timeout.Token);
                await ExchangeAsync(peers, 2, timeout.Token);
                await Task.WhenAll(sessions).WaitAsync(timeout.Token);
            }
        }
        finally
        {
            ConnectionThread.Start = start;
            foreach (var peers in opened)
            {
                await peers.DisposeAsync();
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - Watchers end with their connections and a later connection starts one", Timeout = 30000)]
    public async Task DisposeAsync_LastConnections_ShouldEndWatchers()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        int retire = SocketWatcher.RetireMilliseconds;
        try
        {
            await using (var peers = await ThreadedTcpPeers.ConnectAsync(200, timeout.Token))
            {
                // Both ends of 200 connections need more than three watchers.
                SocketWatcher.Watchers.ShouldBeGreaterThan(3);

                // Act
                SocketWatcher.RetireMilliseconds = 100;
            }

            // Assert
            while (SocketWatcher.Watchers > 1)
            {
                await Task.Delay(50, timeout.Token);
            }

            await using var next = await ThreadedTcpPeers.ConnectAsync(200, timeout.Token);
            var sessions = next.Servers.Select(server => EchoAsync(server, 1, timeout.Token)).ToArray();
            await ExchangeAsync(next, 1, timeout.Token);
            await Task.WhenAll(sessions).WaitAsync(timeout.Token);
        }
        finally
        {
            SocketWatcher.RetireMilliseconds = retire;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - An incomplete message survives an examined but unconsumed read", Timeout = 30000)]
    public async Task AdvanceTo_ExaminedPartialMessage_ShouldWaitForMoreBytes()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        await peers.Client.Output.WriteAsync(new byte[] { 1, 2 }, timeout.Token);
        var read = await peers.Server.Input.ReadAtLeastAsync(2, timeout.Token);
        peers.Server.Input.AdvanceTo(read.Buffer.GetPosition(1), read.Buffer.End);

        var pending = peers.Server.Input.ReadAsync(timeout.Token);
        pending.IsCompleted.ShouldBeFalse();
        await peers.Client.Output.WriteAsync(new byte[] { 3 }, timeout.Token);

        read = await pending;
        read.Buffer.ToArray().ShouldBe(new byte[] { 2, 3 });
        peers.Server.Input.AdvanceTo(read.Buffer.End);
    }

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - Repeated abort races with a worker poll, the watcher or a busy reader", Timeout = 30000)]
    [InlineData("poll")]
    [InlineData("watcher")]
    [InlineData("reader")]
    public async Task Abort_DuringReadOrCallback_ShouldEndExactlyOnce(string state)
    {
        using CancellationTokenSource timeout = new(_timeout);
        for (int i = 0; i < 16; i++)
        {
            await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
            using ManualResetEventSlim release = new();
            int closed = 0;
            TaskCompletionSource notified = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = peers.Server.ConnectionClosed.Register(() =>
            {
                Interlocked.Increment(ref closed);
                notified.TrySetResult();
            });
            Task? occupied = null;
            Task<ReadResult>? waiting = null;
            if (state == "reader")
            {
                TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                occupied = HoldWorkerAsync(peers.Server, entered, release, timeout.Token);
                await peers.Client.Output.WriteAsync(new byte[] { 1 }, timeout.Token);
                await entered.Task.WaitAsync(timeout.Token);
            }
            else
            {
                if (state == "poll")
                {
                    var first = peers.Server.Input.ReadAsync(timeout.Token);
                    await peers.Client.Output.WriteAsync(new byte[] { 1 }, timeout.Token);
                    peers.Server.Input.AdvanceTo((await first).Buffer.End);
                    if (!peers.Server.HasWorker)
                    {
                        // On a busy machine the 100 ms of its worker can be over already. Take a new connection.
                        i--;
                        continue;
                    }
                }
                waiting = peers.Server.Input.ReadAsync(timeout.Token).AsTask();
                waiting.IsCompleted.ShouldBeFalse();
            }

            try
            {
                await TcpTestTransport.AbortTogetherAsync(peers.Server, timeout.Token);

                peers.Server.State.ShouldBe(ConnectionState.Aborted);
                await notified.Task.WaitAsync(timeout.Token);
                closed.ShouldBe(1);
                if (waiting is not null)
                {
                    var end = await waiting.WaitAsync(timeout.Token);
                    end.IsCompleted.ShouldBeTrue();
                    peers.Server.Input.AdvanceTo(end.Buffer.End);
                }
            }
            finally
            {
                release.Set();
                if (occupied is not null)
                {
                    await occupied.WaitAsync(timeout.Token);
                }
            }
        }
    }

    // With a limit of one, a worker that still belongs to a connection of an earlier test is a crowd.
    private static async Task WaitForFreeWorkersAsync(CancellationToken cancellationToken)
    {
        int limit = ThreadedTcpConnection.ThreadLimit;
        ThreadedTcpConnection.ThreadLimit = 1;
        try
        {
            while (ConnectionWorker.IsCrowded)
            {
                await Task.Delay(1, cancellationToken);
            }
        }
        finally { ThreadedTcpConnection.ThreadLimit = limit; }
    }

    private static async Task<bool> EchoAsync(IDuplexConnection server, int count, CancellationToken cancellationToken)
    {
        bool usedPool = false;
        for (int i = 0; i < count; i++)
        {
            var read = await server.Input.ReadAsync(cancellationToken).ConfigureAwait(false);
            usedPool |= Thread.CurrentThread.IsThreadPoolThread;
            byte[] data = read.Buffer.ToArray();
            server.Input.AdvanceTo(read.Buffer.End);
            await server.Output.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }
        return usedPool;
    }

    private static async Task ExchangeAsync(ThreadedTcpPeers peers, byte number, CancellationToken cancellationToken, int start = 0)
    {
        for (int i = start; i < peers.Clients.Count; i++)
        {
            byte[] data = [(byte)(i + number)];
            await peers.Clients[i].Output.WriteAsync(data, cancellationToken);
            (await peers.Clients[i].Input.ReadExactlyAsync(data.Length, cancellationToken)).ShouldBe(data);
        }
    }

    private static async Task AnswerAndHoldAsync(IDuplexConnection server, ManualResetEventSlim release, CancellationToken cancellationToken)
    {
        var read = await server.Input.ReadAsync(cancellationToken).ConfigureAwait(false);
        server.Input.AdvanceTo(read.Buffer.End);
        bool usedPool = Thread.CurrentThread.IsThreadPoolThread;
        await server.Output.WriteAsync(new byte[] { usedPool ? (byte)1 : (byte)0 }, cancellationToken).ConfigureAwait(false);
        if (!usedPool)
        {
            release.Wait(cancellationToken);
        }
    }

    private static async Task HoldWorkerAsync(IDuplexConnection server, TaskCompletionSource entered,
        ManualResetEventSlim release, CancellationToken cancellationToken)
    {
        var read = await server.Input.ReadAsync(cancellationToken).ConfigureAwait(false);
        server.Input.AdvanceTo(read.Buffer.End);
        Thread.CurrentThread.IsThreadPoolThread.ShouldBeFalse();
        entered.TrySetResult();
        release.Wait(cancellationToken);
    }
}
