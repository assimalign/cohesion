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
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Orders competing DDL at catalog confirmation and at the table grant.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlConditionalDdlTests
{
    /// <summary>
    /// A concurrent creator can win before reservation or after both private trees exist.
    /// </summary>
    /// <param name="prepared">Whether both trees have been built before the winner enters.</param>
    /// <param name="conditional">Whether the losing statement allows an occupied name.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - CREATE TABLE checks the name again at reservation and publication")]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ExecuteAsync_CompetingCreateTable_ShouldRespectConditionAndRetirePrivateTreesAsync(bool prepared, bool conditional)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var winner = await database.CreateSessionAsync(token);
        await using var loser = await database.CreateSessionAsync(token);
        string statement = "CREATE TABLE " + (conditional ? "IF NOT EXISTS " : "") + "t(a INT PRIMARY KEY, b INT UNIQUE)";
        var owners = new List<ulong>();
        database.Catalog.IndexBuildStarted += owners.Add;
        var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var competing = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var publish = new ManualResetEventSlim();
        int roots = 0;
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            if (stage != "root-committed" || ++roots != 2) { return; }
            built.SetResult();
            publish.Wait(token);
            competing.SetResult(Thread.CurrentThread);
        };
        Task<DatabaseResult>? losing = null;
        try
        {
            // Act
            if (prepared)
            {
                losing = StartAsync(loser, statement, token);
                await built.Task.WaitAsync(token);
            }
            await DuringConfirmationAsync(database, winner, "CREATE TABLE t(winner INT)", async () =>
            {
                if (prepared) { publish.Set(); }
                else
                {
                    SqlPlanExecutor.ReferencedTablesLocked = () => competing.SetResult(Thread.CurrentThread);
                    losing = StartAsync(loser, statement, token);
                }
                var thread = await competing.Task.WaitAsync(token);
                while ((thread.ThreadState & ThreadState.WaitSleepJoin) == 0)
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Yield();
                }
                losing!.IsCompleted.ShouldBeFalse();
            }, token);

            // Assert
            if (conditional)
            {
                (await losing!.WaitAsync(token)).AffectedCount.ShouldBe(0);
                loser.LastStatementMetrics!.SelfCommits.ShouldBe(0);
            }
            else
            {
                var failure = await Should.ThrowAsync<DatabaseException>(() => losing!.WaitAsync(token));
                failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03049");
            }
            database.Catalog.Tables.ShouldHaveSingleItem().Columns.ShouldHaveSingleItem().Name.ShouldBe("winner");
            owners.Count.ShouldBe(prepared ? 2 : 0);
            database.IndexManager.ExportRegistrations().ShouldBeEmpty();
            database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
            await ReclamationWait.DrainReclamationAsync(database, token);
            await ReclamationWait.WaitDoneAsync(database, owners, token);
            database.Catalog.CaptureTableReclamations().ShouldBeEmpty();
        }
        finally
        {
            publish.Set();
            SqlPlanExecutor.IndexBuildBoundary = null;
            SqlPlanExecutor.ReferencedTablesLocked = null;
        }
    }

    /// <summary>
    /// A waiter observes removal, completed index creation or a changed table when it receives X.
    /// </summary>
    /// <param name="first">The statement holding the grant through confirmation.</param>
    /// <param name="second">The statement queued for the same grant.</param>
    /// <param name="outcome">The expected effect of the waiter.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - DROP TABLE and CREATE INDEX recheck the table after waiting for X")]
    [InlineData("DROP TABLE t", "DROP TABLE IF EXISTS t", "absent")]
    [InlineData("CREATE INDEX ix ON t(v)", "CREATE INDEX IF NOT EXISTS ix ON t(v)", "exists")]
    [InlineData("ALTER TABLE t ALTER COLUMN v TYPE BIGINT", "CREATE INDEX ix ON t(v)", "replaced")]
    [InlineData("ALTER TABLE t ADD COLUMN extra INT", "CREATE INDEX ix ON t(v)", "extended")]
    public async Task ExecuteAsync_TableGrantWait_ShouldUseCurrentTableAsync(string first, string second, string outcome)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var holding = await database.CreateSessionAsync(token);
        await using var waiting = await database.CreateSessionAsync(token);
        await holding.ExecuteAsync("CREATE TABLE t(v INT)", cancellationToken: token);
        await holding.ExecuteAsync("INSERT INTO t VALUES(1)", cancellationToken: token);
        int builds = 0;
        database.Catalog.IndexBuildStarted += _ => Interlocked.Increment(ref builds);
        using var listener = new LockWaitListener(database.Name);
        var queued = ObserveWait(listener);
        Task<DatabaseResult>? secondResult = null;

        // Act
        await DuringConfirmationAsync(database, holding, first, async () =>
        {
            secondResult = StartAsync(waiting, second, token);
            await queued.WaitAsync(token);
            secondResult.IsCompleted.ShouldBeFalse();
        }, token);

        // Assert
        if (outcome == "replaced")
        {
            var failure = await Should.ThrowAsync<DatabaseException>(() => secondResult!.WaitAsync(token));
            failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS04064");
            builds.ShouldBe(0);
            database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
            return;
        }
        (await secondResult!.WaitAsync(token)).AffectedCount.ShouldBe(0);
        waiting.LastStatementMetrics!.SelfCommits.ShouldBe(outcome == "extended" ? 1 : 0);
        if (outcome == "absent") { database.Catalog.Tables.ShouldBeEmpty(); }
        else
        {
            builds.ShouldBe(1);
            var table = database.Catalog.Tables.ShouldHaveSingleItem();
            table.Columns.Count.ShouldBe(outcome == "extended" ? 2 : 1);
            database.Catalog.GetIndexes(table.ObjectId).ShouldHaveSingleItem().Name.ShouldBe("ix");
            await ReclamationWait.ReadSurvivingTreeAsync(database, database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem(), 1, token);
        }
    }

    /// <summary>
    /// Reusing a column name cannot redirect a planned index to a new physical ordinal.
    /// </summary>
    /// <param name="sql">An index using the replaced column as a key, payload or predicate input.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Index creation rejects a reused column name before reserving a tree")]
    [InlineData("CREATE INDEX ix ON t(v)")]
    [InlineData("CREATE INDEX ix ON t(id) INCLUDE (v)")]
    [InlineData("CREATE INDEX ix ON t(id) WHERE v > 0")]
    public async Task ExecuteAsync_IndexColumnRecreatedDuringWait_ShouldRefuseBeforeBuildAsync(string sql)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE t(id INT, v INT)", cancellationToken: token);
        var table = database.Catalog.Tables.ShouldHaveSingleItem();
        int builds = 0;
        database.Catalog.IndexBuildStarted += _ => Interlocked.Increment(ref builds);
        using var listener = new LockWaitListener(database.Name);
        var queued = ObserveWait(listener);
        var holder = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        Task<DatabaseResult> creating;
        try
        {
            await database.Coordinator.LockManager.AcquireAsync(holder.Sequence, LockResource.Object(table.ObjectId), LockMode.Exclusive, token);

            // Act
            creating = StartAsync(session, sql, token);
            await queued.WaitAsync(token);
            await database.Catalog.DropColumnAsync("dbo", "t", "v", token);
            var replacement = await database.Catalog.AddColumnAsync("dbo", "t", table.Columns[1], token);
            replacement.GetPhysicalOrdinal(1).ShouldNotBe(table.GetPhysicalOrdinal(1));
        }
        finally { await database.Coordinator.RollbackAsync(holder, CancellationToken.None); }

        // Assert
        var failure = await Should.ThrowAsync<DatabaseException>(() => creating.WaitAsync(token));
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS04064");
        builds.ShouldBe(0);
        database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
    }

    private static Task ObserveWait(LockWaitListener listener)
    {
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Observed = item => { if (item.EventName == "LockWaitStart") { queued.TrySetResult(); } };
        return queued.Task;
    }

    private static SqlDatabaseEngine CreateEngine() => SqlDatabaseEngine.Create("conditional-ddl", new()
    {
        StorageStrategy = new FaultInjectingJournalSqlStorageStrategy(durable: true),
        Durability = StorageCommitDurability.Grouped,
    });

    private static Task<DatabaseResult> StartAsync(SqlDatabaseSession session, string sql, CancellationToken token)
        => DedicatedTestTask.Run(async () => await session.ExecuteAsync(sql, cancellationToken: token), token);

    private static async Task DuringConfirmationAsync(SqlDatabase database, SqlDatabaseSession session, string sql,
        Func<Task> compete, CancellationToken token)
    {
        var storage = SqlTestCatalog.Storage(database);
        var original = storage.OnCommitPending;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        storage.OnCommitPending = () =>
        {
            if (pending.TrySetResult()) { release.Wait(token); }
            storage.FlushPendingCommits();
        };
        try
        {
            var writing = StartAsync(session, sql, token);
            try
            {
                await pending.Task.WaitAsync(token);
                await compete().WaitAsync(token);
            }
            finally { release.Set(); }
            (await writing.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
        }
        finally { storage.OnCommitPending = original; }
    }
}
