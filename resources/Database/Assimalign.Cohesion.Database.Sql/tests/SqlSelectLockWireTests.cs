using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises SELECT locks across the SQL wire, including failure before delivery and
/// peer loss while the server owns a partial or complete set of grants.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlSelectLockWireTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Wire delivery returns the sorted series projection and holds only its base row")]
    public async Task QueryAsync_JoinedSeries_ShouldReturnProjectedValuesAndHoldTheSelectedLock()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var harness = await ServerTestHarness.StartAsync();
        harness.Engine.TryGetDatabase(ServerTestHarness.DatabaseName, out var database).ShouldBeTrue();
        await using var client = SqlClient.Create(new()
        {
            Settings = new() { Database = ServerTestHarness.DatabaseName, Principal = "workers", EndPoint = harness.Listener.EndPoint, MaxPoolSize = 2 },
            ConnectionFactory = harness.Listener.CreateFactory(),
        });
        await using var worker = await client.ConnectAsync(token);
        await using var other = await client.ConnectAsync(token);
        await worker.ExecuteAsync("BEGIN", cancellationToken: token);

        var rows = await worker.QueryAsync("SELECT users.id, g.n, g.pos FROM users CROSS JOIN " +
            "generate_series(1,2) WITH ORDINALITY AS g(n,pos) ORDER BY 1 DESC,2 LIMIT 1 FOR UPDATE OF users",
            cancellationToken: token);
        var row = rows.ShouldHaveSingleItem();
        row.FieldCount.ShouldBe(3);
        row[0].ShouldBe(2);
        row[1].ShouldBe(1);
        row[2].ShouldBe(1L);
        var failure = await Should.ThrowAsync<SqlClientException>(() => other.QueryAsync(
            "SELECT id FROM users WHERE id=2 FOR UPDATE NOWAIT", cancellationToken: token).AsTask());
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04077");
        (await other.QueryAsync("SELECT id FROM users WHERE id=1 FOR UPDATE NOWAIT", cancellationToken: token))
            .ShouldHaveSingleItem()[0].ShouldBe(1);
        await worker.ExecuteAsync("COMMIT", cancellationToken: token);
        AssertGrants(database!, Targets(database!), held: false);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Wire SELECT locks preserve wait policy and transaction state on both transports")]
    [InlineData(false, "READ COMMITTED")]
    [InlineData(true, "READ COMMITTED")]
    [InlineData(false, "REPEATABLE READ")]
    [InlineData(true, "REPEATABLE READ")]
    public async Task QueryAsync_TwoWorkers_ShouldLockDifferentRowsAndAllowSharedReads(bool tcp, string isolation)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = SqlDatabaseEngine.Create("wire-locks", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using IDuplexConnectionListener listener = tcp
            ? TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0))
            : new InMemoryConnectionListener();
        await using var server = SqlDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(token);
        await using var client = SqlClient.Create(new()
        {
            Settings = new() { Database = "db", Principal = "workers", EndPoint = listener.EndPoint, MaxPoolSize = 2 },
            ConnectionFactory = tcp ? new TcpConnectionFactory() : ((InMemoryConnectionListener)listener).CreateFactory(),
        });
        await using var worker = await client.ConnectAsync(token);
        await using var other = await client.ConnectAsync(token);
        await worker.ExecuteAsync("CREATE TABLE jobs (id INT, v INT)", cancellationToken: token);
        await worker.ExecuteAsync("INSERT INTO jobs VALUES (1,0),(2,0)", cancellationToken: token);
        string begin = "BEGIN ISOLATION LEVEL " + isolation;
        await worker.ExecuteAsync(begin, cancellationToken: token);
        await other.ExecuteAsync(begin, cancellationToken: token);

        // Act / Assert
        const string next = "SELECT id FROM jobs ORDER BY id LIMIT 1 FOR UPDATE SKIP LOCKED";
        (await worker.QueryAsync(next, cancellationToken: token)).ShouldHaveSingleItem()[0].ShouldBe(1);
        var failure = await Should.ThrowAsync<SqlClientException>(async () => await other.QueryAsync(
            "SELECT id FROM jobs WHERE id=1 FOR SHARE NOWAIT", cancellationToken: token));
        failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04077");
        failure.ConnectionUsable.ShouldBeTrue();
        (await other.QueryAsync(next, cancellationToken: token)).ShouldHaveSingleItem()[0].ShouldBe(2);
        await worker.ExecuteAsync("COMMIT", cancellationToken: token);
        await other.ExecuteAsync("ROLLBACK", cancellationToken: token);

        await worker.ExecuteAsync(begin, cancellationToken: token);
        const string share = "SELECT id FROM jobs ORDER BY id FOR SHARE NOWAIT";
        var plan = await worker.QueryAsync("EXPLAIN ANALYZE " + share, cancellationToken: token);
        plan.ShouldContain(row => Equals(row[2], "LockRows"));
        (await other.QueryAsync(share, cancellationToken: token)).Count.ShouldBe(2);
        using var waits = new LockWaitListener(database.Name);
        var queued = ObserveWaitAsync(waits);
        var writing = other.ExecuteAsync("UPDATE jobs SET v=1 WHERE id=2", cancellationToken: token).AsTask();
        (await Task.WhenAny(queued, writing).WaitAsync(token)).ShouldBeSameAs(queued);
        writing.IsCompleted.ShouldBeFalse();
        await worker.ExecuteAsync("COMMIT", cancellationToken: token);
        (await writing.WaitAsync(token)).ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Late SELECT conflicts and encoding failures precede the first result frame and undo all grants")]
    [InlineData(true, "CS04064")]
    [InlineData(false, "CS05045")]
    public async Task ExecuteAsync_LateFailure_ShouldReturnOnlyErrorAndKeepTransaction(bool conflict, string code)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var harness = await ServerTestHarness.StartAsync();
        harness.Engine.TryGetDatabase(ServerTestHarness.DatabaseName, out var database).ShouldBeTrue();
        var targets = Targets(database!);
        await using var peer = await harness.DialAsync();
        await peer.HandshakeAsync();
        await peer.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute,
            ProtocolExecuteMessage.Create(conflict ? "BEGIN" : "BEGIN ISOLATION LEVEL READ COMMITTED").Encode());
        await peer.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
        var session = (SqlDatabaseServerSession)harness.Server.Sessions.ShouldHaveSingleItem();
        var transaction = session.DatabaseSession!.CurrentTransaction.ShouldNotBeNull();
        await using var writer = await database!.CreateSessionAsync(token);
        using var waits = new LockWaitListener(database.Name);
        var queued = ObserveWaitAsync(waits);
        if (conflict)
        {
            await writer.ExecuteAsync("BEGIN", cancellationToken: token);
            await writer.ExecuteAsync("UPDATE users SET name='new' WHERE id=2", cancellationToken: token);
        }
        else { session.ExecuteResultOverride = () => new ResultDeliveryFailureSet("value"); }

        // Act
        await peer.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute,
            ProtocolExecuteMessage.Create("SELECT id FROM users ORDER BY id FOR UPDATE").Encode());
        if (conflict)
        {
            await queued.WaitAsync(token);
            await writer.ExecuteAsync("COMMIT", cancellationToken: token);
        }

        // Assert.
        var error = ProtocolErrorMessage.Decode((await peer.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        peer.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        error.Message.ShouldNotContain(code + ":", Case.Sensitive);
        session.ExecuteResultOverride = null;
        var metrics = session.DatabaseSession!.LastStatementMetrics.ShouldNotBeNull();
        metrics.ResultPreparation.ShouldBeNull();
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        transaction.State.ShouldBe(TransactionState.Active);
        AssertGrants(database, targets, held: false);
        await peer.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("COMMIT").Encode());
        await peer.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
        transaction.State.ShouldBe(TransactionState.Committed);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - TCP reset releases a locking SELECT during a row wait or after its first result row")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExecuteAsync_TcpReset_ShouldAbortAndReleaseEveryLock(bool duringWait, bool useConnectionThreads)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = SqlDatabaseEngine.Create("reset-locks", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var holder = await database.CreateSessionAsync(token);
        await holder.ExecuteAsync("CREATE TABLE users (id INT)", cancellationToken: token);
        await holder.ExecuteAsync("INSERT INTO users VALUES (1),(2)", cancellationToken: token);
        var targets = Targets(database);
        if (duringWait)
        {
            await holder.ExecuteAsync("BEGIN", cancellationToken: token);
            await using var result = (DatabaseResultSet)await holder.ExecuteAsync(
                "SELECT id FROM users WHERE id=2 FOR UPDATE", cancellationToken: token);
        }
        await using var listener = new GatedTcpListener(useConnectionThreads);
        await using var server = SqlDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(token);
        using var socket = await TcpResetPeer.ConnectReadyAsync(listener.EndPoint, "db", token);
        using var stream = new NetworkStream(socket, ownsSocket: false);
        await using var writer = ProtocolFrameWriter.Create(stream, leaveOpen: true);
        await using var reader = ProtocolFrameReader.Create(stream, leaveOpen: true);
        var session = (SqlDatabaseServerSession)server.Sessions.ShouldHaveSingleItem();
        await SendAsync("BEGIN");
        (await reader.ReadFrameAsync(token)).ShouldNotBeNull().Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
        var ready = (await reader.ReadFrameAsync(token)).ShouldNotBeNull();
        ready.Type.ShouldBe(ProtocolMessageType.Ready);
        ProtocolTransactionStatusMessage.Decode(ready.Payload.Span).Status.ShouldBe(ProtocolTransactionStatus.Active);
        var transaction = session.DatabaseSession!.CurrentTransaction.ShouldNotBeNull();
        using var waits = new LockWaitListener(database.Name);
        var queued = ObserveWaitAsync(waits);

        // Act
        await SendAsync("SELECT id FROM users ORDER BY id FOR UPDATE");
        if (duringWait) { await queued.WaitAsync(token); }
        else
        {
            (await reader.ReadFrameAsync(token)).ShouldNotBeNull().Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.ResultHeader);
            (await reader.ReadFrameAsync(token)).ShouldNotBeNull().Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.ResultRow);
            await listener.Accepted.ShouldNotBeNull().Blocked.WaitAsync(token);
        }
        AssertGrants(database, targets, held: true);
        TcpResetPeer.Reset(socket);
        await session.Completion.WaitAsync(token);

        // Assert. The waiting peer has ended while its blocker is still active.
        transaction.State.ShouldBe(TransactionState.RolledBack);
        if (duringWait) { await holder.ExecuteAsync("ROLLBACK", cancellationToken: token); }
        AssertGrants(database, targets, held: false);

        async Task SendAsync(string sql)
        {
            await writer.WriteFrameAsync(new ProtocolFrame((ProtocolMessageType)SqlProtocolMessageType.Execute,
                ProtocolExecuteMessage.Create(sql).Encode()), token);
            await writer.FlushAsync(token);
        }
    }

    private static Task ObserveWaitAsync(LockWaitListener waits)
    {
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        waits.Observed = item => { if (item.EventName == "LockWaitStart") { queued.TrySetResult(); } };
        return queued.Task;
    }

    private static List<LockResource> Targets(SqlDatabase database)
    {
        database.Catalog.TryGetTable("dbo", "users", out var table).ShouldBeTrue();
        var targets = new List<LockResource> { LockResource.Object(table.ObjectId) };
        using var units = database.DataStorage.GetUnitIterator(table.ObjectId);
        while (units.MoveNext())
        {
            var row = units.Current;
            targets.Add(SqlRowVersions.Lock(table, SqlRowId.Stored(row.PageId, row.SlotIndex)));
        }
        targets.Count.ShouldBe(3);
        return targets;
    }

    private static void AssertGrants(SqlDatabase database, List<LockResource> targets, bool held)
    {
        var locks = database.Coordinator.LockManager;
        var probe = new TransactionSequence(ulong.MaxValue);
        try
        {
            foreach (var target in targets)
            {
                locks.TryAcquire(probe, target, LockMode.Exclusive).ShouldBe(!held);
            }
        }
        finally { locks.ReleaseAll(probe); }
    }

    private sealed class GatedTcpListener : DuplexConnectionListener
    {
        private readonly TcpConnectionListener _listener;

        internal GatedTcpListener(bool useConnectionThreads)
        {
            _listener = TcpConnectionListener.Create(options =>
            {
                options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0);
                options.UseConnectionThreads = useConnectionThreads;
            });
        }

        internal BlockingOutputListener.BlockingConnection? Accepted { get; private set; }
        public override ListenerId Id => _listener.Id;
        public override EndPoint EndPoint => _listener.EndPoint;
        public override ConnectionCapabilities Capabilities => _listener.Capabilities;
        public override ValueTask BindAsync(CancellationToken cancellationToken = default) => _listener.BindAsync(cancellationToken);
        public override ValueTask DisposeAsync() => _listener.DisposeAsync();

        protected override async ValueTask<IDuplexConnection> AcceptCoreAsync(CancellationToken cancellationToken = default)
        {
            // Authenticate, Ready, the BEGIN answer and the SELECT answer each write once
            // and flush explicitly. Hold the fourth explicit flush until TCP close cancels it.
            return Accepted = new BlockingOutputListener.BlockingConnection(
                await _listener.AcceptAsync(cancellationToken), blockedFlush: -8, holdOutputAfterAbort: false);
        }
    }
}
