using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlDefinitionWaitTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - A waiter binds like a fresh statement after DDL")]
    [InlineData("ALTER TABLE t ADD extra INT")]
    [InlineData("ALTER TABLE t DROP COLUMN spare")]
    [InlineData("ALTER TABLE t DROP COLUMN v")]
    [InlineData("ALTER TABLE t RENAME TO moved")]
    [InlineData("ALTER TABLE t RENAME v TO value2")]
    [InlineData("ALTER TABLE t RENAME spare TO unused")]
    [InlineData("ALTER TABLE t ALTER v TYPE BIGINT")]
    [InlineData("ALTER TABLE t ALTER v SET NOT NULL")]
    [InlineData("TRUNCATE t")]
    [InlineData("DROP TABLE t")]
    [InlineData("CREATE UNIQUE INDEX by_v ON t(v)")]
    public async Task ExecuteAsync_QueuedBehindDdl_ShouldUsePublishedDefinition(string change)
    {
        // Arrange
        string[] statements =
        [
            "SELECT t.v FROM t JOIN s ON t.id=s.k",
            "SELECT * FROM t",
            "SELECT v FROM t FOR UPDATE",
            "INSERT INTO t(id,v) VALUES(2,9)",
            "INSERT INTO t(id) VALUES(2)",
            "INSERT INTO t(id,v) SELECT k+1,k FROM s",
            "INSERT INTO t(id,v) VALUES(2,9) RETURNING *",
            "INSERT INTO t(id,v) VALUES(1,9) ON CONFLICT(id) DO UPDATE SET v=EXCLUDED.v",
            "INSERT INTO t(id,v) VALUES(2,4) ON CONFLICT DO NOTHING",
            "UPDATE t SET v=v+1",
            "UPDATE t SET v=k+5 FROM s WHERE t.id=s.k",
            "DELETE FROM t WHERE v=4",
            "MERGE INTO t USING s ON t.id=s.k WHEN MATCHED THEN UPDATE SET v=8",
            "EXPLAIN ANALYZE SELECT t.v FROM t JOIN s ON t.id=s.k",
            "CREATE TABLE copied AS SELECT t.v FROM t JOIN s ON t.id=s.k",
            "ALTER TABLE t ADD more INT",
            "CREATE INDEX by_id ON t(id)",
            "DROP TABLE t"
        ];

        // Act / Assert
        foreach (string sql in statements) { await CompareAsync(change, sql); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An explicit transaction also rebinds after waiting")]
    [InlineData(IsolationLevel.ReadCommitted, "ALTER TABLE t RENAME v TO other", "UPDATE t SET v=6")]
    [InlineData(IsolationLevel.ReadCommitted, "TRUNCATE t", "INSERT INTO t(id) VALUES(2)")]
    [InlineData(IsolationLevel.ReadCommitted, "ALTER TABLE t ALTER v TYPE BIGINT", "UPDATE t SET v=6 RETURNING *")]
    [InlineData(IsolationLevel.Snapshot, "ALTER TABLE t ADD extra INT", "INSERT INTO t(id) VALUES(2) RETURNING *")]
    [InlineData(IsolationLevel.Snapshot, "ALTER TABLE t DROP COLUMN spare", "UPDATE t SET v=6")]
    [InlineData(IsolationLevel.Snapshot, "ALTER TABLE t ALTER v SET NOT NULL", "INSERT INTO t(id) VALUES(2)")]
    public Task ExecuteAsync_TransactionWaiting_ShouldRebind(IsolationLevel isolation, string change, string sql)
        // Arrange / Act / Assert
        => CompareAsync(change, sql, isolation);

    private static async Task CompareAsync(string change, string sql, IsolationLevel? isolation = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("wait-test", new());
        var waiting = await engine.CreateDatabaseAsync("waiting", token);
        var fresh = await engine.CreateDatabaseAsync("fresh", token);
        await using var ddl = await waiting.CreateSessionAsync(token);
        await using var actor = await waiting.CreateSessionAsync(token);
        await using var reference = await fresh.CreateSessionAsync(token);
        foreach (var session in new[] { ddl, reference })
        {
            await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY,v INT,spare INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO t VALUES(1,4,7)", cancellationToken: token);
            await session.ExecuteAsync("CREATE TABLE s(k INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO s VALUES(1)", cancellationToken: token);
        }
        string context = $"{change} then {sql}";
        await using var transaction = isolation is { } level ? await actor.BeginTransactionAsync(level, token) : null;
        var holder = await waiting.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        var resource = LockResource.Object(waiting.Catalog.Tables.Single(table => table.Name == "t").ObjectId);
        await waiting.Coordinator.LockManager.AcquireAsync(holder.Sequence, resource, LockMode.Exclusive, token);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new LockWaitListener(waiting.Name);
        listener.Observed = item =>
        {
            if (item.EventName == "LockWaitStart" && !first.TrySetResult()) { second.TrySetResult(); }
        };
        var changing = ddl.ExecuteAsync(change, cancellationToken: token).AsTask();
        using var release = new ManualResetEventSlim();
        Task<string> pending;
        try
        {
            await Task.WhenAny(first.Task, changing).WaitAsync(token);
            if (changing.IsCompleted) { await changing; }
            first.Task.IsCompleted.ShouldBeTrue(context);
            // A single-table scan takes no object grant. Hold its snapshot at the planner.
            if (sql == "SELECT * FROM t")
            {
                SqlQueryExecutor.BeforePlan = _ => { second.TrySetResult(); release.Wait(token); };
            }
            pending = DedicatedTestTask.Run(() => AnswerAsync(actor, sql, token), token);
            await Task.WhenAny(second.Task, pending).WaitAsync(token);
            if (pending.IsCompleted) { throw new InvalidOperationException($"{context}: did not wait, {await pending}"); }
            await waiting.Coordinator.RollbackAsync(holder, token);
            await changing;
        }
        finally
        {
            SqlQueryExecutor.BeforePlan = null;
            release.Set();
            if (holder.State == TransactionState.Active) { await waiting.Coordinator.RollbackAsync(holder, CancellationToken.None); }
        }
        string actual = await pending;
        if (transaction is not null) { await transaction.CommitAsync(token); }

        // A nonlocking reader, including the source of CTAS, keeps the rows and column
        // types of its own snapshot when publication replaces the physical owner.
        bool retained = change is "TRUNCATE t" or "ALTER TABLE t ALTER v TYPE BIGINT" &&
            (sql.StartsWith("SELECT", StringComparison.Ordinal) && !sql.Contains("FOR UPDATE", StringComparison.Ordinal)
                || sql.StartsWith("EXPLAIN", StringComparison.Ordinal) || sql.StartsWith("CREATE TABLE", StringComparison.Ordinal));
        if (!retained) { await reference.ExecuteAsync(change, cancellationToken: token); }
        await using var other = isolation is { } mode ? await reference.BeginTransactionAsync(mode, token) : null;
        string expected = await AnswerAsync(reference, sql, token);
        if (other is not null) { await other.CommitAsync(token); }
        if (retained) { await reference.ExecuteAsync(change, cancellationToken: token); }
        actual.ShouldBe(expected, context);
        var names = fresh.Catalog.Tables.Select(table => table.Name).Order().ToArray();
        waiting.Catalog.Tables.Select(table => table.Name).Order().ToArray().ShouldBe(names, context);
        foreach (var name in names)
        {
            string query = $"SELECT * FROM {name} ORDER BY 1";
            (await AnswerAsync(ddl, query, token)).ShouldBe(await AnswerAsync(reference, query, token), context);
            Indexes(waiting, name).ShouldBe(Indexes(fresh, name), context);
        }
    }

    private static string[] Indexes(SqlDatabase database, string name)
        => database.Catalog.GetIndexes(database.Catalog.Tables.Single(table => table.Name == name).ObjectId)
            .Select(index => index.Name).Order().ToArray();

    private static async Task<string> AnswerAsync(SqlDatabaseSession session, string sql, CancellationToken token)
    {
        try
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: token);
            var answer = new List<string> { result.Status.ToString(), result.AffectedCount.ToString() };
            if (result is DatabaseResultSet set)
            {
                await using (set)
                {
                    answer.AddRange(set.Columns.Select(column => $"{column.Name}:{column.Type}:{column.IsNullable}"));
                    await foreach (var row in set.GetRowsAsync(token))
                    {
                        answer.Add(string.Join(",", Enumerable.Range(0, row.FieldCount).Select(i => row.GetValue(i) ?? "NULL")));
                    }
                }
            }
            return string.Join("|", answer);
        }
        catch (DatabaseException failure)
        {
            return string.Join("|", failure.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));
        }
    }
}
