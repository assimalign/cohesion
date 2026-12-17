using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

[Collection(nameof(KeyValueDatabaseEventSourceCollection))]
public sealed class KeyValueServerDrainTests
{
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A visible session exposes its pump completion through rollback and removal")]
    public async Task Completion_BeforePumpStarts_ShouldWaitForTeardown()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        long current = KeyValueDatabaseEventSource.Log.CurrentServerSessions;
        await using var listener = new BlockingOutputListener(int.MaxValue);
        await using var engine = KeyValueDatabaseEngine.Create("session-completion", new());
        await engine.CreateDatabaseAsync("db", token);
        await using var server = KeyValueDatabaseServer.Create(engine, new() { Listener = listener });
        var (entered, release) = PausePump(server);
        await server.StartAsync(token);
        await using var peer = await listener.Factory.ConnectAsync(listener.EndPoint, token);

        // Act
        KeyValueDatabaseServerSession session;
        Task completion;
        try
        {
            var paused = await entered.WaitAsync(token);
            session = server.Sessions.ShouldHaveSingleItem().ShouldBeOfType<KeyValueDatabaseServerSession>();
            session.ShouldBeSameAs(paused);
            completion = session.Completion;
            completion.IsCompleted.ShouldBeFalse();
            KeyValueDatabaseEventSource.Log.CurrentServerSessions.ShouldBe(current + 1);
        }
        finally
        {
            release.TrySetResult();
        }

        await using var channel = new ProtocolChannel(peer.AsStream(), KeyValueProtocol.Family, leaveOpen: true);
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup,
            new ProtocolStartupMessage(ProtocolVersion.Current, "db", "tester").Encode()), token);
        (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.Authenticate);
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty), token);
        (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.Ready);
        var transaction = await session.DatabaseSession.ShouldNotBeNull().BeginTransactionAsync(token);
        transaction.State.ShouldBe(TransactionState.Active);
        session.Completion.ShouldBeSameAs(completion);
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Terminate, ReadOnlyMemory<byte>.Empty), token);
        await completion.WaitAsync(token);

        // Assert
        server.Sessions.ShouldBeEmpty();
        transaction.State.ShouldBe(TransactionState.RolledBack);
        KeyValueDatabaseEventSource.Log.CurrentServerSessions.ShouldBe(current);
        (await listener.Accepted).Disposals.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Disposing a newly registered session waits for pump teardown")]
    public async Task DisposeAsync_BeforePumpStarts_ShouldWaitForTeardown()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var listener = new BlockingOutputListener(int.MaxValue);
        await using var engine = KeyValueDatabaseEngine.Create("session-dispose", new());
        await using var server = KeyValueDatabaseServer.Create(engine, new() { Listener = listener });
        var (entered, release) = PausePump(server);
        await server.StartAsync(token);
        await using var peer = await listener.Factory.ConnectAsync(listener.EndPoint, token);
        var connection = await listener.Accepted.WaitAsync(token);

        // Act
        KeyValueDatabaseServerSession session;
        Task first;
        Task second;
        try
        {
            var paused = await entered.WaitAsync(token);
            session = server.Sessions.ShouldHaveSingleItem().ShouldBeOfType<KeyValueDatabaseServerSession>();
            session.ShouldBeSameAs(paused);
            first = session.DisposeAsync().AsTask();
            second = session.DisposeAsync().AsTask();
            first.IsCompleted.ShouldBeFalse();
            second.IsCompleted.ShouldBeFalse();
            connection.Disposals.ShouldBe(0);
        }
        finally
        {
            release.TrySetResult();
        }

        // Assert
        await first.WaitAsync(token);
        session.Completion.IsCompletedSuccessfully.ShouldBeTrue();
        server.Sessions.ShouldBeEmpty();
        await second.WaitAsync(token);
        connection.Aborts.ShouldBe(1);
        connection.Disposals.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Disposal releases a session that never started")]
    public async Task DisposeAsync_NeverStarted_ShouldReleaseConnectionOnce()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var listener = new BlockingOutputListener(int.MaxValue);
        await using var engine = KeyValueDatabaseEngine.Create("unstarted-session", new());
        await using var server = KeyValueDatabaseServer.Create(engine, new() { Listener = listener });
        await listener.BindAsync(token);
        await using var peer = await listener.Factory.ConnectAsync(listener.EndPoint, token);
        var connection = (BlockingOutputListener.BlockingConnection)await listener.AcceptAsync(token);
        var session = new KeyValueDatabaseServerSession(server, connection, server.ServerOptions, engine, DatabaseAuthenticator.AllowAll);

        // Act
        await session.DisposeAsync().AsTask().WaitAsync(token);
        await session.DisposeAsync().AsTask().WaitAsync(token);

        // Assert
        session.Completion.IsCompletedSuccessfully.ShouldBeTrue();
        connection.Disposals.ShouldBe(1);
        server.Sessions.ShouldBeEmpty();
    }

    private static (Task<KeyValueDatabaseServerSession> Entered, TaskCompletionSource Release) PausePump(KeyValueDatabaseServer server)
    {
        var entered = new TaskCompletionSource<KeyValueDatabaseServerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.BeforeSessionPump = session =>
        {
            entered.SetResult(session);
            return release.Task;
        };
        return (entered.Task, release);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Soft stop during the final Ready flush still sends its terminal notice")]
    public async Task RunAsync_SoftStopDuringReadyFlush_ShouldDeliverUnavailable()
    {
        // Arrange: Authenticate uses flushes 1/2; Ready is delivered by flush 3, then
        // its explicit flush 4 waits cooperatively for the soft-stop cancellation.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var listener = new BlockingOutputListener(-4);
        await using var engine = KeyValueDatabaseEngine.Create("ready-drain", new());
        await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var server = KeyValueDatabaseServer.Create(engine, new()
        {
            Listener = listener, ShutdownDrainTimeout = TimeSpan.FromSeconds(2),
        });
        await server.StartAsync(timeout.Token);
        await using var peer = await listener.Factory.ConnectAsync(listener.EndPoint, timeout.Token);
        var accepted = await listener.Accepted.WaitAsync(timeout.Token);
        await using var channel = new ProtocolChannel(peer.AsStream(), KeyValueProtocol.Family, leaveOpen: true);
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup,
            new ProtocolStartupMessage(ProtocolVersion.Current, "db", "tester").Encode()), timeout.Token);
        (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.Authenticate);
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty), timeout.Token);
        (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.Ready);
        await accepted.Blocked.WaitAsync(timeout.Token);

        // Act
        Task stopped = server.StopAsync(timeout.Token);
        var terminal = (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldNotBeNull();

        // Assert
        terminal.Type.ShouldBe(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(terminal.Payload.Span).Code.ShouldBe(ProtocolErrorCode.Unavailable);
        await stopped;
        accepted.PendingOperations.ShouldBe(0);
        accepted.Disposals.ShouldBe(1);
        server.Sessions.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Terminal errors abort blocked writes, flushes and output completion within one drain budget")]
    [InlineData(1)] // The complete frame write flushes the pipe.
    [InlineData(2)] // The explicit flush after the complete frame write.
    [InlineData(0)] // Output completion has no cancellation parameter.
    [InlineData(-1)] // A cooperative write can unwind inline inside token cancellation.
    public async Task RunAsync_BlockedTerminalOutput_ShouldAbortAndReleaseSession(int blockedFlush)
    {
        // Arrange: exercise both token-aware writes and I/O released only by abort.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var drainTimeout = TimeSpan.FromMilliseconds(100);
        var log = KeyValueDatabaseEventSource.Log;
        long current = log.CurrentServerSessions;
        long total = log.TotalServerSessions;
        await using var listener = new BlockingOutputListener(blockedFlush);
        await using var engine = KeyValueDatabaseEngine.Create("terminal-drain", new());
        await using var server = KeyValueDatabaseServer.Create(engine, new() { Listener = listener, ShutdownDrainTimeout = drainTimeout });
        await server.StartAsync(token);
        await using var peer = await listener.Factory.ConnectAsync(listener.EndPoint, token);
        var connection = await listener.Accepted.WaitAsync(token);
        await using var channel = new ProtocolChannel(peer.AsStream(), KeyValueProtocol.Family, leaveOpen: true);
        KeyValueDatabaseServerSession? session = null;

        try
        {
            // Act: a missing database triggers a terminal shared Error before authentication.
            await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup,
                new ProtocolStartupMessage(ProtocolVersion.Current, "absent", "tester").Encode()), token);
            await channel.Writer.FlushAsync(token);
            await connection.Blocked.WaitAsync(token);
            session = server.Sessions.ShouldHaveSingleItem().ShouldBeOfType<KeyValueDatabaseServerSession>();
            await connection.Aborted.WaitAsync(token);
            await session.Completion.WaitAsync(token);

            // Assert: the deadline aborted I/O before teardown released its registry entry.
            session.Completion.IsCompletedSuccessfully.ShouldBeTrue();
            connection.Aborts.ShouldBe(1);
            connection.Disposals.ShouldBe(1);
            connection.PendingOperations.ShouldBe(0);
            connection.Flushes.ShouldBe(blockedFlush == 0 ? 2 : Math.Abs(blockedFlush));
            connection.Completions.ShouldBe(blockedFlush == 0 ? 1 : 0);
            connection.FlushTokenCanBeCanceled.ShouldBeTrue();
            connection.ConnectionClosed.IsCancellationRequested.ShouldBeTrue();
            server.Sessions.ShouldBeEmpty();
            log.CurrentServerSessions.ShouldBe(current);
            log.TotalServerSessions.ShouldBe(total + 1);
        }
        finally
        {
            // Also releases the old implementation when the regression fails.
            connection.ReleaseOutput();
            connection.Abort();
            await server.StopAsync(token);
            if (session is not null) { await session.Completion.WaitAsync(token); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Terminal drain retains the session until aborted output completion has unwound")]
    public async Task RunAsync_AbortWithPendingCompletion_ShouldJoinBeforeReleasingSession()
    {
        // Arrange: abort closes the connection, but the output operation has a separate unwind gate.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var log = KeyValueDatabaseEventSource.Log;
        long current = log.CurrentServerSessions;
        long total = log.TotalServerSessions;
        await using var listener = new BlockingOutputListener(0, holdOutputAfterAbort: true);
        await using var engine = KeyValueDatabaseEngine.Create("terminal-join", new());
        await using var server = KeyValueDatabaseServer.Create(engine, new() { Listener = listener, ShutdownDrainTimeout = TimeSpan.FromMilliseconds(100) });
        await server.StartAsync(token);
        await using var peer = await listener.Factory.ConnectAsync(listener.EndPoint, token);
        var connection = await listener.Accepted.WaitAsync(token);
        await using var channel = new ProtocolChannel(peer.AsStream(), KeyValueProtocol.Family, leaveOpen: true);

        try
        {
            // Act: wait for the deadline's abort, keeping completion blocked until assertions finish.
            await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup,
                new ProtocolStartupMessage(ProtocolVersion.Current, "absent", "tester").Encode()), token);
            await channel.Writer.FlushAsync(token);
            await connection.Blocked.WaitAsync(token);
            var session = server.Sessions.ShouldHaveSingleItem().ShouldBeOfType<KeyValueDatabaseServerSession>();
            await connection.Aborted.WaitAsync(token);

            // Assert: no abandoned completion task or premature session/counter release.
            session.Completion.IsCompleted.ShouldBeFalse();
            connection.PendingOperations.ShouldBe(1);
            connection.Completions.ShouldBe(1);
            connection.Aborts.ShouldBe(1);
            connection.Disposals.ShouldBe(0);
            server.Sessions.ShouldHaveSingleItem().ShouldBeSameAs(session);
            log.CurrentServerSessions.ShouldBe(current + 1);
            connection.ReleaseOutput();
            await session.Completion.WaitAsync(token);
            connection.PendingOperations.ShouldBe(0);
            connection.Disposals.ShouldBe(1);
            server.Sessions.ShouldBeEmpty();
            log.CurrentServerSessions.ShouldBe(current);
            log.TotalServerSessions.ShouldBe(total + 1);
        }
        finally
        {
            connection.ReleaseOutput();
            connection.Abort();
            await server.StopAsync(token);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - An unread idle peer releases its session before the outer drain deadline")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_UnreadIdlePeer_ShouldCompleteWithoutOuterAbort(bool shutdown)
    {
        // Arrange: the peer stays open and does not consume the terminal notice.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var listener = new BlockingOutputListener(int.MaxValue);
        await using var engine = KeyValueDatabaseEngine.Create("idle-linger", new());
        await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var server = KeyValueDatabaseServer.Create(engine, new()
        {
            Listener = listener, MaxSessions = 1,
            IdleTimeout = shutdown ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(100),
            ShutdownDrainTimeout = TimeSpan.FromDays(1),
        });
        await server.StartAsync(timeout.Token);
        await using var peer = await listener.Factory.ConnectAsync(listener.EndPoint, timeout.Token);
        var accepted = await listener.Accepted.WaitAsync(timeout.Token);
        await using var channel = new ProtocolChannel(peer.AsStream(), KeyValueProtocol.Family, leaveOpen: true);
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup,
            new ProtocolStartupMessage(ProtocolVersion.Current, "db", "tester").Encode()), timeout.Token);
        (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.Authenticate);
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty), timeout.Token);
        (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.Ready);
        var session = server.Sessions.ShouldHaveSingleItem().ShouldBeOfType<KeyValueDatabaseServerSession>();

        try
        {
            // Act: the safety token is the only test wait limit.
            if (shutdown) { await server.StopAsync(timeout.Token).WaitAsync(timeout.Token); }
            else { await session.Completion.WaitAsync(timeout.Token); }

            // Assert: neither the peer nor the outer budget ended this wait.
            timeout.IsCancellationRequested.ShouldBeFalse();
            accepted.Aborts.ShouldBe(0);
            accepted.Completions.ShouldBe(1);
            accepted.Disposals.ShouldBe(1);
            server.Sessions.ShouldBeEmpty();
            if (!shutdown)
            {
                await using var replacement = await listener.Factory.ConnectAsync(listener.EndPoint, timeout.Token);
                await using var replacementChannel = new ProtocolChannel(replacement.AsStream(), KeyValueProtocol.Family, leaveOpen: true);
                await replacementChannel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup,
                    new ProtocolStartupMessage(ProtocolVersion.Current, "db", "tester").Encode()), timeout.Token);
                (await replacementChannel.Reader.ReadFrameAsync(timeout.Token)).ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.Authenticate);
            }
        }
        finally
        {
            accepted.Abort();
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A disposed drain reader is a closed transport")]
    public async Task RunAsync_DisposedDrainReader_ShouldCloseWithoutCleanupWarning()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Warning);
        await using var listener = new BlockingOutputListener(int.MaxValue);
        await using var engine = KeyValueDatabaseEngine.Create("disposed-drain", new());
        await using var server = KeyValueDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(timeout.Token);
        await using var peer = await listener.Factory.ConnectAsync(listener.EndPoint, timeout.Token);
        var accepted = await listener.Accepted.WaitAsync(timeout.Token);
        accepted.CloseInputOnDrain = true;
        await using var channel = new ProtocolChannel(peer.AsStream(), KeyValueProtocol.Family, leaveOpen: true);
        while (server.Sessions.Count == 0) { await Task.Delay(1, timeout.Token); }
        var session = server.Sessions.ShouldHaveSingleItem().ShouldBeOfType<KeyValueDatabaseServerSession>();

        // Act
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup,
            new ProtocolStartupMessage(ProtocolVersion.Current, "absent", "tester").Encode()), timeout.Token);
        await session.Completion.WaitAsync(timeout.Token);

        // Assert
        accepted.Completions.ShouldBe(1);
        accepted.Disposals.ShouldBe(1);
        recorder.Events.Where(item => item.EventName == "SessionCleanupFailed").ShouldBeEmpty();
        server.Sessions.ShouldBeEmpty();
    }
}
