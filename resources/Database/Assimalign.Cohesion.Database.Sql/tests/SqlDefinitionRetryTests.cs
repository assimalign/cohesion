using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlDefinitionRetryTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Replanning continues until success, cancellation or the statement deadline")]
    [InlineData("complete")]
    [InlineData("cancel")]
    [InlineData("timeout")]
    public async Task ExecuteAsync_RepeatedChanges_ShouldRespectRequestLifetime(string end)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        await using var engine = SqlDatabaseEngine.Create("many-rebinds", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var actor = await database.CreateSessionAsync();
        await using var editor = await database.CreateSessionAsync();
        await actor.ExecuteAsync("CREATE TABLE t(v INT, a INT)");
        await actor.ExecuteAsync("INSERT INTO t VALUES(1,0)");
        if (end == "timeout") { actor.StatementTimeout = TimeSpan.FromMilliseconds(500); }
        int attempts = 0;
        const string sql = "UPDATE t SET v=v+1";
        SqlQueryExecutor.AfterPlan = (request, _) =>
        {
            if (request.Statement.SqlExpression.Text != sql) { return; }
            attempts++;
            if (end == "complete" && attempts > 25) { return; }
            editor.ExecuteAsync(attempts % 2 == 0 ? "ALTER TABLE t RENAME b TO a" : "ALTER TABLE t RENAME a TO b",
                cancellationToken: guard.Token).GetAwaiter().GetResult();
            if (end == "cancel" && attempts == 4) { caller.Cancel(); }
        };

        // Act
        try
        {
            var execution = actor.ExecuteAsync(sql, cancellationToken: caller.Token).AsTask();

            // Assert
            if (end == "complete")
            {
                (await execution).AffectedCount.ShouldBe(1);
                attempts.ShouldBe(26);
            }
            else if (end == "cancel")
            {
                await Should.ThrowAsync<OperationCanceledException>(() => execution);
                attempts.ShouldBe(4);
            }
            else
            {
                var error = await Should.ThrowAsync<SqlTimeoutException>(() => execution);
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05043");
                attempts.ShouldBeGreaterThan(1);
            }
        }
        finally { SqlQueryExecutor.AfterPlan = null; }
        (await RowsAsync(actor, "SELECT v FROM t")).ShouldBe([[end == "complete" ? 2 : 1]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A retry keeps the transaction's table grant through replanning")]
    [InlineData("DELETE FROM t WHERE id=1 RETURNING id")]
    [InlineData("SELECT id FROM t FOR UPDATE")]
    [InlineData("UPDATE t SET v=s.k FROM s WHERE t.id=s.k RETURNING id")]
    public async Task ExecuteAsync_RetryInTransaction_ShouldKeepGrantedLock(string sql)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("retry-grants", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var actor = await database.CreateSessionAsync(token);
        await using var editor = await database.CreateSessionAsync(token);
        await editor.ExecuteAsync("CREATE TABLE t(id INT, v INT)", cancellationToken: token);
        await editor.ExecuteAsync("INSERT INTO t VALUES(1,0)", cancellationToken: token);
        await editor.ExecuteAsync("CREATE TABLE s(k INT)", cancellationToken: token);
        await editor.ExecuteAsync("INSERT INTO s VALUES(1)", cancellationToken: token);
        var target = LockResource.Object(database.Catalog.Tables.Single(table => table.Name == "t").ObjectId);
        var locks = database.Coordinator.LockManager;
        await using var transaction = await actor.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        var probe = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        int attempts = 0;
        bool held = false;
        SqlQueryExecutor.AfterPlan = (request, _) =>
        {
            if (request.Statement.SqlExpression.Text != sql) { return; }
            if (++attempts == 1)
            {
                ready.SetResult();
                resume.Wait(token);
                return;
            }
            var mark = locks.MarkStatement(probe.Sequence);
            held = !locks.TryAcquire(probe.Sequence, target, LockMode.Exclusive);
            locks.ReleaseSince(mark);
        };
        var pending = DedicatedTestTask.Run(() => RowsAsync(actor, sql), token);
        try
        {
            await Task.WhenAny(ready.Task, pending).WaitAsync(token);
            if (pending.IsCompleted) { await pending; }

            // Act
            await editor.ExecuteAsync("ALTER TABLE t ADD extra INT", cancellationToken: token);
            resume.Set();
            var rows = await pending.WaitAsync(token);

            // Assert
            rows.ShouldBe([[1]]);
            attempts.ShouldBe(2);
            held.ShouldBeTrue();
            await transaction.RollbackAsync(token);
            locks.TryAcquire(probe.Sequence, target, LockMode.Exclusive).ShouldBeTrue();
        }
        finally
        {
            SqlQueryExecutor.AfterPlan = null;
            resume.Set();
            await database.Coordinator.RollbackAsync(probe, CancellationToken.None);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An old snapshot stops after two attempts and stays usable")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_TruncatedAfterBegin_ShouldStopOnStableGeneration(bool wire)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var harness = await SqlClientTestHarness.StartAsync();
        var database = await harness.Engine.OpenDatabaseAsync(SqlClientTestHarness.DatabaseName, token);
        await using var writer = await database.CreateSessionAsync(token);
        await using var local = await database.CreateSessionAsync(token);
        await using var connection = await harness.Client.ConnectAsync(token);
        const string begin = "BEGIN ISOLATION LEVEL REPEATABLE READ";
        const string update = "UPDATE users SET id=3";
        const string count = "SELECT COUNT(*) FROM users";
        if (wire) { await connection.ExecuteAsync(begin, cancellationToken: token); }
        else { await local.ExecuteAsync(begin, cancellationToken: token); }
        await writer.ExecuteAsync("TRUNCATE users", cancellationToken: token);
        int attempts = 0;
        SqlQueryExecutor.BeforePlan = _ => Interlocked.Increment(ref attempts);

        // Act / Assert
        try
        {
            if (wire)
            {
                var error = await Should.ThrowAsync<SqlClientException>(() => connection.ExecuteAsync(update, cancellationToken: token).AsTask());
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04006");
                error.ConnectionUsable.ShouldBeTrue();
            }
            else
            {
                var error = await Should.ThrowAsync<DatabaseTransactionAbortedException>(() => local.ExecuteAsync(update, cancellationToken: token).AsTask());
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04006");
                error.Message.ShouldContain("after this transaction began", Case.Sensitive);
            }
            attempts.ShouldBe(2);
        }
        finally { SqlQueryExecutor.BeforePlan = null; }
        if (wire)
        {
            (await connection.QueryAsync(count, cancellationToken: token)).ShouldHaveSingleItem()[0].ShouldBe(2L);
            await connection.ExecuteAsync("COMMIT", cancellationToken: token);
        }
        else
        {
            (await RowsAsync(local, count)).ShouldBe([[2L]]);
            await local.ExecuteAsync("COMMIT", cancellationToken: token);
        }
        (await RowsAsync(writer, count)).ShouldBe([[0L]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A retry sends no row that the failed attempt had encoded")]
    public async Task QueryAsync_ChangedAfterFirstEncodedRow_ShouldSendSecondAttemptOnly()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(token);
        var serverSession = (SqlDatabaseServerSession)harness.Server.Sessions.ShouldHaveSingleItem();
        var failing = new ResultDeliveryFailureSet("definition");
        int attempts = 0;
        serverSession.ExecuteResultOverride = () => ++attempts == 1 ? failing : new SqlMaterializedResultSet(
            [new() { Name = "value", Ordinal = 0, Type = DatabaseType.String }], [["first"], ["second"]]);

        // Act
        var rows = await connection.QueryAsync("INSERT INTO users VALUES (3,'c',300) RETURNING name", cancellationToken: token);
        serverSession.ExecuteResultOverride = null;

        // Assert
        attempts.ShouldBe(2);
        failing.RowsVisited.ShouldBe(1);
        failing.Disposed.ShouldBeTrue();
        rows.Select(row => row.GetString(0)).ShouldBe(["first", "second"]);
        (await connection.QueryAsync("SELECT name FROM users WHERE id=3", cancellationToken: token)).ShouldHaveSingleItem()[0].ShouldBe("c");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Rewrite by name resolves a changed description after the lock wait")]
    public async Task RewriteTableAsync_ChangedDuringWait_ShouldRewriteCurrentTable()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("rewrite-rebind", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(v INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES (3)");
        var table = database.Catalog.Tables.Single();
        var holder = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        await database.Coordinator.LockManager.AcquireAsync(holder.Sequence, LockResource.Object(table.ObjectId), LockMode.Exclusive, token);
        using var listener = new LockWaitListener(database.Name);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Observed = item => { if (item.EventName == "LockWaitStart") { queued.TrySetResult(); } };

        // Act
        var rewrite = database.RewriteTableAsync("dbo", "t", token).AsTask();
        try
        {
            await queued.Task.WaitAsync(token);
            await database.Catalog.RenameColumnAsync(table, "v", "n", new Dictionary<string, string>(), token);
        }
        finally { await database.Coordinator.RollbackAsync(holder, CancellationToken.None); }
        await rewrite;

        // Assert
        database.Catalog.Tables.Single().ObjectId.ShouldNotBe(table.ObjectId);
        (await RowsAsync(session, "SELECT n FROM t")).ShouldBe([[3]]);
    }
}
