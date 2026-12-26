using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;

// Deviates from RootNamespace because each model supplies its own engine, storage and protocol family.
namespace Assimalign.Cohesion.Database.Tests;

// The open of a database belongs to the server. A login waits for it and does not end it.
public sealed partial class DatabaseContractTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - A login that waits too long for an open is told so, and the open goes on for the next login")]
    public async Task Handshake_OpenOutlivesTheDeadline_ShouldAnswerAndKeepTheOpenAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(TimeSpan.FromSeconds(2), authenticator: null, timeout.Token);

        // Act: the second login starts while the open of the first one runs. Both deadlines pass.
        var first = host.LoginAsync(timeout.Token);
        await host.Opening.WaitAsync(timeout.Token);
        var second = host.LoginAsync(timeout.Token);
        var refusals = await Task.WhenAll(first, second);
        var last = host.LoginAsync(timeout.Token);
        host.Release();

        // Assert
        foreach (var refusal in refusals)
        {
            refusal.ShouldBe((ProtocolErrorCode.Unavailable, "CK06009", "Database 'Sales' is still being opened. Connect again later."));
        }
        (await last).ShouldBe((null, null, null));
        host.Opens.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A login that waits too long for an open hears nothing about it when its authentication fails")]
    public async Task Handshake_RejectedPrincipal_ShouldWithholdTheRunningOpenAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(TimeSpan.FromSeconds(2), new RefusingAuthenticator(), timeout.Token);

        // Act
        var refusal = await host.LoginAsync(timeout.Token);

        // Assert
        refusal.ShouldBe((ProtocolErrorCode.AuthenticationFailed, null, "Authentication failed for principal 'tester'."));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A login that waits too long for an open and then says nothing is dropped after one more timeout")]
    public async Task Handshake_SilentAfterTheDeadline_ShouldBeDroppedAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(TimeSpan.FromSeconds(1), authenticator: null, timeout.Token);
        await using var peer = await host.ConnectAsync("Sales", timeout.Token);

        // Act
        var challenge = await peer.Channel.Reader.ReadFrameAsync(timeout.Token);
        var end = await peer.Channel.Reader.ReadFrameAsync(timeout.Token);

        // Assert
        challenge.ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.Authenticate);
        end.ShouldBeNull();
        host.Opens.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A caller without a principal hears first that the database is still being opened, and is refused when it is open")]
    public async Task Handshake_CallerWithoutPrincipal_ShouldHearOfTheRunningOpenFirstAsync()
    {
        // Arrange: the principals are in the database, so nobody can look the caller up before it is open.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(TimeSpan.FromSeconds(2), new AcceptingAuthenticator(CreateCaller("svc-app")), timeout.Token);

        // Act
        var early = await host.LoginAsync(timeout.Token);
        host.Release();
        var late = await host.LoginAsync(timeout.Token);

        // Assert
        (early.Error, early.Code).ShouldBe((ProtocolErrorCode.Unavailable, "CK06009"));
        (late.Error, late.Code).ShouldBe((ProtocolErrorCode.NotAuthorized, "CK07107"));
        host.Opens.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - An open goes on after the login that started it has left")]
    public async Task Handshake_PeerLeavesDuringTheOpen_ShouldKeepTheOpenAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(Timeout.InfiniteTimeSpan, authenticator: null, timeout.Token);
        await using (await host.ConnectAsync("Sales", timeout.Token))
        {
            await host.Opening.WaitAsync(timeout.Token);
        }
        while (host.Server.Sessions.Count != 0) { await Task.Delay(10, timeout.Token); }

        // Act
        var next = host.LoginAsync(timeout.Token);
        host.Release();

        // Assert
        (await next).ShouldBe((null, null, null));
        host.Opens.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A login opens a database again that was closed after its first open")]
    public async Task Handshake_DatabaseClosedSinceItsOpen_ShouldOpenItAgainAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(Timeout.InfiniteTimeSpan, authenticator: null, timeout.Token);
        host.Release();
        (await host.LoginAsync(timeout.Token)).ShouldBe((null, null, null));
        while (host.Server.Sessions.Count != 0) { await Task.Delay(10, timeout.Token); }

        // Act
        await (await host.Engine.OpenDatabaseAsync("Sales", timeout.Token)).DisposeAsync();
        var next = await host.LoginAsync(timeout.Token);

        // Assert
        next.ShouldBe((null, null, null));
        host.Opens.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A failed open is not kept: the next login opens the database again")]
    public async Task Handshake_FailedOpen_ShouldOpenAgainForTheNextLoginAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(Timeout.InfiniteTimeSpan, authenticator: null, timeout.Token);
        host.Failure = new IOException("The device is not ready.");
        host.Release();

        // Act
        var refusal = await host.LoginAsync(timeout.Token);
        host.Failure = null;
        var next = await host.LoginAsync(timeout.Token);

        // Assert
        (refusal.Error, refusal.Code).ShouldBe((ProtocolErrorCode.Unavailable, storageCode));
        next.ShouldBe((null, null, null));
        host.Opens.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Logins that wait for one open hear the same failure, and the next one starts a new open")]
    public async Task OpenAsync_SeveralWaitersOfAFailedOpen_ShouldFailTogetherAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await SlowOpenHost.StartAsync(Timeout.InfiniteTimeSpan, authenticator: null, timeout.Token);
        host.Failure = new IOException("The device is not ready.");
        var opens = new DatabaseServerOpens<DatabaseInstance>(host.Engine);

        // Act: a name is not case-sensitive, so both calls ask for one database. A second call that did
        // not join would wait for the engine's lock, so it runs on a thread that the test can leave.
        var first = opens.OpenAsync("Sales", CancellationToken.None);
        await host.Opening.WaitAsync(timeout.Token);
        Task<DatabaseInstance>? second = null;
        await Task.Run(() => { second = opens.OpenAsync("SALES", CancellationToken.None); }, timeout.Token).WaitAsync(timeout.Token);
        host.Release();
        var failure = await Should.ThrowAsync<DatabaseException>(() => first);
        host.Failure = null;
        var next = opens.OpenAsync("Sales", CancellationToken.None);

        // Assert
        second.ShouldBeSameAs(first);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(storageCode);
        next.ShouldNotBeSameAs(first);
        (await next).Name.ToString().ShouldBe("Sales");
        host.Opens.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A server that stops ends a login that has its timeout once more, without waiting for that")]
    public async Task StopAsync_LoginPastItsDeadline_ShouldEndItAtOnceAsync()
    {
        // Arrange: the login has six more seconds from the challenge.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(TimeSpan.FromSeconds(6), authenticator: null, timeout.Token);
        await using var peer = await host.ConnectAsync("Sales", timeout.Token);
        await peer.Channel.Reader.ReadFrameAsync(timeout.Token);
        long challenged = Stopwatch.GetTimestamp();

        // Act
        var stop = host.Server.StopAsync(timeout.Token);
        var end = await peer.Channel.Reader.ReadFrameAsync(timeout.Token);
        var waited = Stopwatch.GetElapsedTime(challenged);
        host.Release();
        await stop;

        // Assert
        end.ShouldBeNull();
        waited.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A server that stops ends its logins at once and waits for a running open")]
    public async Task StopAsync_DuringAnOpen_ShouldWaitForItAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(Timeout.InfiniteTimeSpan, authenticator: null, timeout.Token);
        await using var peer = await host.ConnectAsync("Sales", timeout.Token);
        await host.Opening.WaitAsync(timeout.Token);

        // Act
        var stop = host.Server.StopAsync(timeout.Token);
        while (host.Server.Sessions.Count != 0) { await Task.Delay(10, timeout.Token); }

        // A stop that does not wait for the open would end now. A right one cannot, however long this waits.
        bool stoppedDuringTheOpen = await Task.WhenAny(stop, Task.Delay(100, timeout.Token)) == stop;
        host.Release();
        await stop;

        // Assert: nothing of the server is left in the engine, which can still open the database.
        stoppedDuringTheOpen.ShouldBeFalse();
        host.Running.ShouldBeFalse();
        (await host.Engine.OpenDatabaseAsync("Sales", timeout.Token)).Name.ToString().ShouldBe("Sales");
        host.Engine.FailedOpens.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A server that stops cancels the open of a login that waits for the open of another database")]
    public async Task StopAsync_LoginWaitsForAnotherOpen_ShouldCancelItsOpenAsync()
    {
        // Arrange: the engine opens one database at a time, so the second login waits in its lookup.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(Timeout.InfiniteTimeSpan, authenticator: null, timeout.Token);
        await using var first = await host.ConnectAsync("Sales", timeout.Token);
        await host.Opening.WaitAsync(timeout.Token);
        await using var second = await host.ConnectAsync("Stock", timeout.Token);
        while (host.Server.Sessions.Count != 2) { await Task.Delay(10, timeout.Token); }

        // Act
        var stop = host.Server.StopAsync(timeout.Token);
        while (host.Server.Sessions.Count > 1) { await Task.Delay(10, timeout.Token); }
        host.Release();
        await stop;

        // Assert
        host.Opens.ShouldBe(1);
        host.Engine.FailedOpens.ShouldBeEmpty();
    }

    // A server over one stored database. Its storage stops inside the open until it is released.
    private sealed class SlowOpenHost : IAsyncDisposable
    {
        private readonly string _root;
        private readonly InMemoryConnectionListener _listener = new();
        private readonly TaskCompletionSource _opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new();
        private int _opens;
        private volatile bool _running;

        private SlowOpenHost(string root)
        {
            _root = root;
        }

        internal DatabaseEngine Engine { get; private set; } = null!;
        internal DatabaseServer Server { get; private set; } = null!;

        /// <summary>
        /// Completes when the storage is inside the open.
        /// </summary>
        internal Task Opening => _opening.Task;
        internal int Opens => Volatile.Read(ref _opens);
        internal bool Running => _running;
        internal Exception? Failure { get; set; }

        internal static async Task<SlowOpenHost> StartAsync(TimeSpan authenticationTimeout, DatabaseAuthenticator? authenticator, CancellationToken token)
        {
            var host = new SlowOpenHost(Directory.CreateTempSubdirectory().FullName);
            var strategy = new HeaderReadStrategy(await CreateFilesAsync(host._root), block: 0) { Enabled = false, OnWritableOpen = _ => host.Stop() };
            var builder = CreateBuilder().AddServer(options =>
            {
                options.Listener = host._listener;
                options.Authenticator = authenticator;
                options.AuthenticationTimeout = authenticationTimeout;
            });
            builder.Options.StorageStrategy = strategy;
            var engine = await builder.BuildAsync(token);
            host.Engine = engine;
            host.Server = engine.Servers.Single();
            await host.Server.StartAsync(token);
            return host;
        }

        internal void Release() => _released.Set();

        /// <summary>
        /// Connects and names a database, as a client does first.
        /// </summary>
        internal async Task<Peer> ConnectAsync(string database, CancellationToken token)
        {
            var peer = new Peer(await _listener.CreateFactory().ConnectAsync(_listener.EndPoint, token));
            var channel = peer.Channel;
            await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, database, "tester").Encode()), token);
            await channel.Writer.FlushAsync(token);
            return peer;
        }

        /// <summary>
        /// Runs one login to its end. Returns the error the server sent with the code of its diagnostic, or
        /// nulls for a session that is ready.
        /// </summary>
        internal async Task<(ProtocolErrorCode? Error, string? Code, string? Message)> LoginAsync(CancellationToken token)
        {
            await using var peer = await ConnectAsync("Sales", token);
            var channel = peer.Channel;
            (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull().Type.ShouldBe(ProtocolMessageType.Authenticate);
            await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty), token);
            await channel.Writer.FlushAsync(token);
            var frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
            if (frame.Type == ProtocolMessageType.Ready) { return (null, null, null); }

            string? code = null;
            if (frame.Type == ProtocolMessageType.Diagnostics)
            {
                code = ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries.ShouldHaveSingleItem().Code;
                frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
            }
            frame.Type.ShouldBe(ProtocolMessageType.Error);
            var error = ProtocolErrorMessage.Decode(frame.Payload.Span);
            return (error.Code, code, error.Message);
        }

        public async ValueTask DisposeAsync()
        {
            _released.Set();
            await Server.DisposeAsync();
            await Engine.DisposeAsync();
            await _listener.DisposeAsync();
            _released.Dispose();
            Directory.Delete(_root, recursive: true);
        }

        private void Stop()
        {
            Interlocked.Increment(ref _opens);
            _running = true;
            _opening.TrySetResult();
            _released.Wait();
            _running = false;
            if (Failure is not null) { throw Failure; }
        }
    }

    private sealed class Peer : IAsyncDisposable
    {
        private readonly IDuplexConnection _connection;

        internal Peer(IDuplexConnection connection)
        {
            _connection = connection;
            Channel = new ProtocolChannel(connection.AsStream(), Family, leaveOpen: true);
        }

        internal ProtocolChannel Channel { get; }

        public async ValueTask DisposeAsync()
        {
            await Channel.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
