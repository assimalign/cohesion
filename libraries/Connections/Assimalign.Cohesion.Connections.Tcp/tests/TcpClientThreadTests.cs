using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp.Internal;
using Assimalign.Cohesion.Connections.Tcp.Tests.TestObjects;

namespace Assimalign.Cohesion.Connections.Tcp.Tests;

/// <summary>
/// Serializes observations of the process-wide count of callers waiting in Poll.
/// </summary>
[Collection(nameof(EventSourceCollection))]
public sealed class TcpClientThreadTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(15);

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A prompt answer completes the client's read in the call", Timeout = 30000)]
    public async Task ReadAsync_AnswerAlreadyAtSocket_ShouldCompleteSynchronously()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        await peers.Server.Output.WriteAsync(new byte[] { 42 }, timeout.Token);

        var pending = peers.Client.Input.ReadAsync(timeout.Token);

        pending.IsCompletedSuccessfully.ShouldBeTrue();
        var read = await pending;
        read.Buffer.FirstSpan[0].ShouldBe((byte)42);
        peers.Client.Input.AdvanceTo(read.Buffer.End);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A long answer that fills the read buffer keeps the order of its bytes", Timeout = 30000)]
    public async Task ReadAsync_LongAnswerFillsReadBuffer_ShouldPreserveStream()
    {
        // Arrange: without its regular rounds the watcher receives again only when the reader wakes it.
        // The slow bytes at the start end the polling, so the watcher receives the first part of the rest.
        using CancellationTokenSource timeout = new(_timeout);
        using WatcherRoundsOff rounds = new();
        await using var listener = TcpTestTransport.CreateListener(new IPEndPoint(IPAddress.Loopback, 0), true);
        await listener.BindAsync(timeout.Token);
        TcpConnectionFactory factory = new(new TcpConnectionFactoryOptions
        {
            UseConnectionThreads = true,
            MaxReadBufferSize = 16384
        });
        var accepting = listener.AcceptAsync(timeout.Token);
        await using var client = await factory.ConnectAsync(listener.EndPoint, timeout.Token);
        await using var server = await accepting;
        Random random = new(7);
        byte[] sent = new byte[4 * 1024 * 1024];
        random.NextBytes(sent);

        // Act
        Task sending = Task.Run(async () =>
        {
            int start = 0;
            for (; start < 20; start++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(5), timeout.Token);
                await server.Output.WriteAsync(sent.AsMemory(start, 1), timeout.Token);
            }

            await server.Output.WriteAsync(sent.AsMemory(start), timeout.Token);

            await server.Output.CompleteAsync();
        }, timeout.Token);
        ArrayBufferWriter<byte> received = new(sent.Length);
        bool completed = false;
        while (!completed)
        {
            var read = await client.Input.ReadAsync(timeout.Token);
            long taken = random.NextInt64(read.Buffer.Length + 1);
            foreach (var segment in read.Buffer.Slice(0, taken))
            {
                received.Write(segment.Span);
            }

            completed = read.IsCompleted && taken == read.Buffer.Length;
            client.Input.AdvanceTo(read.Buffer.GetPosition(taken));
        }

        await sending;

        // Assert
        received.WrittenSpan.SequenceEqual(sent).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - Warm synchronous reads allocate no operation or buffer", Timeout = 30000)]
    public async Task ReadAsync_WarmImmediateAnswers_ShouldNotAllocate()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        byte[] answer = [42];
        long allocated = 0;
        for (int i = 0; i < 1100; i++)
        {
            await peers.Server.Output.WriteAsync(answer, timeout.Token);
            var input = peers.Client.Input;
            long before = GC.GetAllocatedBytesForCurrentThread();
            var read = input.ReadAsync(timeout.Token);
            if (!read.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("The reply was not available synchronously.");
            }
            var result = await read;
            input.AdvanceTo(result.Buffer.End);
            if (i >= 100) { allocated += GC.GetAllocatedBytesForCurrentThread() - before; }
        }
        allocated.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A delayed answer resumes application code on the pool", Timeout = 30000)]
    public async Task ReadAsync_DelayedAnswer_ShouldResumeOnPool()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);

        var waiting = ReceiveOnPoolAsync(peers.Client, timeout.Token);
        waiting.IsCompleted.ShouldBeFalse();
        await Task.Delay(20, timeout.Token);
        await peers.Server.Output.WriteAsync(new byte[] { 42 }, timeout.Token);

        (await waiting.WaitAsync(timeout.Token)).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - An application can block on its own request's task", Timeout = 30000)]
    public async Task ReadAsync_BlockingCaller_ShouldStillReceiveDelayedAnswer()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = Task.Run(() => WaitForOwnRequest(peers.Client, entered, timeout.Token), timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        (await peers.Server.Input.ReadExactlyAsync(1, timeout.Token))[0].ShouldBe((byte)1);

        await peers.Server.Output.WriteAsync(new byte[] { 42 }, timeout.Token);

        (await blocked.WaitAsync(timeout.Token)).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - Two hundred slow calls relinquish all polling slots before any reply", Timeout = 30000)]
    public async Task ReadAsync_TwoHundredSlowAnswers_ShouldLeaveNoCallersPolling()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(200, timeout.Token);

        var pending = peers.Clients.Select(client => ReceiveOnPoolAsync(client, timeout.Token)).ToArray();

        pending.ShouldAllBe(task => !task.IsCompleted);
        ThreadedTcpConnection.PollingClients.ShouldBe(0);
        peers.Clients.ShouldAllBe(client => !client.HasWorker);
        foreach (var server in peers.Servers)
        {
            await server.Output.WriteAsync(new byte[] { 42 }, timeout.Token);
        }

        (await Task.WhenAll(pending).WaitAsync(timeout.Token)).ShouldAllBe(usedPool => usedPool);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A client whose answers are slow stops polling for them", Timeout = 30000)]
    public async Task ReadAsync_SlowAnswers_ShouldStopPolling()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        for (int i = 0; i < 3; i++)
        {
            peers.Client.ReplyWaits.AreShort.ShouldBeTrue();
            await AnswerAsync(peers, delay: 20, timeout.Token);
        }

        // Act
        int polling = 0;
        Task answers = Task.Run(async () =>
        {
            for (int i = 0; i < 50; i++)
            {
                await AnswerAsync(peers, delay: 5, timeout.Token);
            }
        }, timeout.Token);
        while (!answers.IsCompleted)
        {
            polling = Math.Max(polling, ThreadedTcpConnection.PollingClients);
            Thread.Yield();
        }

        await answers;

        // Assert
        peers.Client.ReplyWaits.AreShort.ShouldBeFalse();
        polling.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - Slow answers among prompt ones do not end the polling", Timeout = 30000)]
    public async Task ReadAsync_SlowAnswersAmongPromptOnes_ShouldKeepPolling()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        byte[] response = [42];

        // Act and assert
        for (int slow = 0; slow < 5; slow++)
        {
            // The watcher can receive an answer before the read begins. Such a read does not wait and
            // does not count. After one hit of its own poll the client keeps the socket.
            while (peers.Client.ReplyWaits.Mean > ReplyWaits.PollTicks / 4)
            {
                await peers.Server.Output.WriteAsync(response, timeout.Token);
                peers.Client.Input.AdvanceTo((await peers.Client.Input.ReadAsync(timeout.Token)).Buffer.End);
            }

            await AnswerAsync(peers, delay: 5, timeout.Token);
            peers.Client.ReplyWaits.AreShort.ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A client whose answers become quick polls for them again", Timeout = 30000)]
    public async Task ReadAsync_QuickAnswersAfterSlowOnes_ShouldPollAgain()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        for (int i = 0; i < 20; i++)
        {
            await AnswerAsync(peers, delay: 5, timeout.Token);
        }

        peers.Client.ReplyWaits.AreShort.ShouldBeFalse();

        // Act: the watcher measures these waits, because the client does not poll.
        while (!peers.Client.ReplyWaits.AreShort)
        {
            await AnswerAsync(peers, delay: 0, timeout.Token);
        }

        // Assert
        await peers.Server.Output.WriteAsync(new byte[] { 42 }, timeout.Token);
        var prompt = peers.Client.Input.ReadAsync(timeout.Token);
        prompt.IsCompletedSuccessfully.ShouldBeTrue();
        peers.Client.Input.AdvanceTo((await prompt).Buffer.End);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - A read that stops polling wakes the watcher", Timeout = 30000)]
    public async Task ReadAsync_SlowAnswerWithoutRegularRounds_ShouldArrive()
    {
        // Arrange
        using CancellationTokenSource timeout = new(_timeout);
        using WatcherRoundsOff rounds = new();
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        // The watcher passes its last round while the client holds the new socket.
        await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);

        // Act
        var waiting = peers.Client.Input.ReadAsync(timeout.Token);
        waiting.IsCompleted.ShouldBeFalse();
        await peers.Server.Output.WriteAsync(new byte[] { 42 }, timeout.Token);
        var read = await waiting;

        // Assert
        read.Buffer.FirstSpan[0].ShouldBe((byte)42);
        peers.Client.Input.AdvanceTo(read.Buffer.End);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - An idle client detects a server close without another read", Timeout = 30000)]
    public async Task ConnectionClosed_AfterClientBecomesIdle_ShouldNoticeServerClose()
    {
        using CancellationTokenSource timeout = new(_timeout);
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = peers.Client.ConnectionClosed.Register(() => closed.TrySetResult());
        await peers.Server.Output.WriteAsync(new byte[] { 42 }, timeout.Token);
        await peers.Client.Input.ReadExactlyAsync(1, timeout.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);

        await peers.Server.DisposeAsync();

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(1), timeout.Token);
        peers.Client.ConnectionClosed.IsCancellationRequested.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - Cancelling a parked read does not consume the next byte", Timeout = 30000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_CanceledAtWatcher_ShouldEndReadAndKeepConnection(bool isClient)
    {
        using CancellationTokenSource timeout = new(_timeout);
        using CancellationTokenSource cancel = new();
        await using var peers = await ThreadedTcpPeers.ConnectAsync(1, timeout.Token);
        var reader = isClient ? peers.Client.Input : peers.Server.Input;
        var writer = isClient ? peers.Server.Output : peers.Client.Output;
        var read = reader.ReadAsync(cancel.Token).AsTask();
        read.IsCompleted.ShouldBeFalse();

        cancel.Cancel();

        var error = await Record.ExceptionAsync(() => read.WaitAsync(TimeSpan.FromSeconds(1), timeout.Token));
        error.ShouldBeAssignableTo<OperationCanceledException>();
        read.IsCanceled.ShouldBeTrue();
        await writer.WriteAsync(new byte[] { 42 }, timeout.Token);
        (await reader.ReadExactlyAsync(1, timeout.Token))[0].ShouldBe((byte)42);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - Reads racing idle selection see every byte exactly once", Timeout = 30000)]
    public async Task ReadAsync_ReclaimRacesWatcher_ShouldPreserveStream()
    {
        using CancellationTokenSource timeout = new(_timeout);
        const int count = 16;
        await using var peers = await ThreadedTcpPeers.ConnectAsync(count, timeout.Token);

        var streams = Enumerable.Range(0, count).Select(i =>
            RaceWatcherAsync(peers.Clients[i], peers.Servers[i], i, timeout.Token));
        await Task.WhenAll(streams).WaitAsync(timeout.Token);
    }

    // The client reads before the server answers, so the read waits for at least the delay.
    private static async Task AnswerAsync(ThreadedTcpPeers peers, int delay, CancellationToken cancellationToken)
    {
        var waiting = peers.Client.Input.ReadAsync(cancellationToken);
        waiting.IsCompleted.ShouldBeFalse();
        if (delay != 0)
        {
            await Task.Delay(delay, cancellationToken);
        }

        await peers.Server.Output.WriteAsync(new byte[] { 42 }, cancellationToken);
        var read = await waiting;
        peers.Client.Input.AdvanceTo(read.Buffer.End);
    }

    private static async Task RaceWatcherAsync(IDuplexConnection client, IDuplexConnection server, int seed,
        CancellationToken cancellationToken)
    {
        Random random = new(seed);
        const int rounds = 32;
        for (int i = 0; i < rounds; i++)
        {
            // Vary the phase relative to the idle scan. Bring each write and read close
            // together, sometimes on opposite sides of the 100 ms boundary.
            await Task.Delay(random.Next(85, 130), cancellationToken);
            byte[] expected = [(byte)seed, (byte)i];
            Task write = SendAfterDelayAsync(server.Output, expected, random.Next(0, 4), cancellationToken);
            await Task.Delay(random.Next(0, 4), cancellationToken);

            (await client.Input.ReadExactlyAsync(expected.Length, cancellationToken)).ShouldBe(expected);
            await write;
        }

        await server.Output.CompleteAsync();
        (await client.Input.ReadToEndAsync(cancellationToken)).ShouldBeEmpty();
    }

    private static async Task SendAfterDelayAsync(PipeWriter writer, byte[] data, int delay, CancellationToken cancellationToken)
    {
        await Task.Delay(delay, cancellationToken);
        await writer.WriteAsync(data, cancellationToken);
    }

    private static bool WaitForOwnRequest(IDuplexConnection client, TaskCompletionSource entered, CancellationToken cancellationToken)
    {
        client.Output.WriteAsync(new byte[] { 1 }, cancellationToken).AsTask().GetAwaiter().GetResult();
        var request = ReceiveOnPoolAsync(client, cancellationToken);
        entered.TrySetResult();
        return request.WaitAsync(cancellationToken).GetAwaiter().GetResult();
    }

    private static async Task<bool> ReceiveOnPoolAsync(IDuplexConnection client, CancellationToken cancellationToken)
    {
        var result = await client.Input.ReadAsync(cancellationToken).ConfigureAwait(false);
        result.Buffer.FirstSpan[0].ShouldBe((byte)42);
        client.Input.AdvanceTo(result.Buffer.End);
        return Thread.CurrentThread.IsThreadPoolThread;
    }
}
