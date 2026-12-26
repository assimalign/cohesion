using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlInsertBatchTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - A failed first, middle or last INSERT batch leaves no rows, keys or locks")]
    [InlineData("null", "CS03024")]
    [InlineData("check", "CS03038")]
    [InlineData("unique", "CS03037")]
    [InlineData("parent", "CS03039")]
    [InlineData("conversion", "CS02022")]
    [InlineData("division", "CS02001")]
    [InlineData("cancel", null)]
    [InlineData("deadline", "CS05043")]
    [InlineData("lock", "CS04044")]
    public async Task ExecuteAsync_FailedBatch_ShouldUndoWholeStatement(string failure, string? code)
    {
        // Three two-column rows fit in 1 KiB. Fail on the second row of each batch,
        // past the lookahead row that caused the preceding bracket to run.
        foreach (bool transaction in new[] { false, true })
        {
            foreach (int position in new[] { 2, 5, 8 })
            {
                // Arrange
                await using var engine = SqlDatabaseEngine.Create("fail", new() { StatementMemoryBudget = 65536 });
                var database = await engine.CreateDatabaseAsync("db");
                await using var session = await database.CreateSessionAsync();
                await using var other = await database.CreateSessionAsync();
                await SetupAsync(session, "CREATE TABLE src(i INT)", "INSERT INTO src SELECT i FROM generate_series(1,9) s(i)",
                    "CREATE TABLE parent(i INT PRIMARY KEY)", "INSERT INTO parent SELECT i FROM generate_series(-1,9) s(i)",
                    "CREATE TABLE dst(i INT PRIMARY KEY REFERENCES parent(i) DEFERRABLE INITIALLY DEFERRED," +
                    " v INT NOT NULL UNIQUE REFERENCES parent(i), CHECK(v>=0))", "INSERT INTO dst VALUES(0,0)",
                    "CREATE TABLE prior(i INT)");
                if (transaction) { await SetupAsync(session, "BEGIN", "INSERT INTO prior VALUES(7)", "SAVEPOINT before_copy"); }
                if (failure is "deadline" or "lock")
                {
                    await SetupAsync(other, "BEGIN", $"INSERT INTO dst VALUES({position},{position})");
                    if (failure == "lock") { session.LockTimeout = TimeSpan.FromMilliseconds(100); }
                    else { session.StatementTimeout = TimeSpan.FromMilliseconds(500); }
                }
                string value = failure switch
                {
                    "null" => "NULL",
                    "check" => "-1",
                    "unique" => "0",
                    "parent" => "10",
                    "conversion" => "'bad'",
                    "division" => $"i/(i-{position})",
                    _ => "i",
                };
                string good = failure == "conversion" ? "CAST(i AS TEXT)" : "i";
                string insert = $"INSERT INTO dst SELECT i,CASE WHEN i={position} THEN {value} ELSE {good} END FROM src";
                using var cancellation = new CancellationTokenSource();
                int applied = 0;
                SqlPlanExecutor.AfterInsertApplied = () => applied++;
                if (failure == "cancel")
                { SqlPlanExecutor.RowDecoded = row => { if (Equals(row[0], position)) { cancellation.Cancel(); } }; }

                // Act
                Exception? error;
                try { error = await Record.ExceptionAsync(() => session.ExecuteAsync(insert, cancellationToken: cancellation.Token).AsTask()); }
                finally
                {
                    SqlPlanExecutor.AfterInsertApplied = null;
                    SqlPlanExecutor.RowDecoded = null;
                    session.LockTimeout = session.StatementTimeout = TimeSpan.Zero;
                    if (other.CurrentTransaction is not null) { await other.ExecuteAsync("ROLLBACK"); }
                }

                // Assert
                if (code is null) { error.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>(); }
                else { error.ShouldBeAssignableTo<DatabaseException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code); }
                applied.ShouldBe(position / 3);
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
                (session.CurrentTransaction is not null).ShouldBe(transaction);
                if (transaction)
                {
                    session.CurrentTransaction!.PendingForeignKeyCount.ShouldBe(0);
                    (await ReadAsync(session, "SELECT i FROM prior")).ShouldBe(new int[][] { [7] });
                }
                (await ReadAsync(session, "SELECT i,v FROM dst")).ShouldBe(new int[][] { [0, 0] });
                foreach (string key in new[] { "i", "v" })
                {
                    (await ReadAsync(session, $"SELECT i,v FROM dst WHERE {key}=0")).ShouldBe(new int[][] { [0, 0] });
                    session.LastStatementMetrics!.AccessPath.ShouldStartWith("seek:", Case.Sensitive);
                    (await ReadAsync(session, $"SELECT i,v FROM dst WHERE {key}=1")).ShouldBeEmpty();
                    session.LastStatementMetrics!.AccessPath.ShouldStartWith("seek:", Case.Sensitive);
                }
                other.LockTimeout = TimeSpan.FromMilliseconds(500);
                const string corrected = "INSERT INTO dst SELECT i,i FROM src";
                await SetupAsync(other, "BEGIN", corrected, "ROLLBACK");
                (await session.ExecuteAsync(corrected)).AffectedCount.ShouldBe(9);
                if (transaction)
                {
                    await SetupAsync(session, "ROLLBACK TO before_copy", "COMMIT");
                    (await ReadAsync(other, "SELECT i FROM prior")).ShouldBe(new int[][] { [7] });
                    (await ReadAsync(other, "SELECT i FROM dst")).ShouldBe(new int[][] { [0] });
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Interrupted undo of an INSERT batch fences commit until rollback")]
    public async Task ExecuteAsync_FailedUndo_ShouldFenceCommit()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("undo", new() { StatementMemoryBudget = 4096 });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE src(i INT)", "INSERT INTO src VALUES(1),(2),(3)",
            "CREATE TABLE dst(i INT CHECK(i<3))", "BEGIN");
        var context = session.CurrentTransaction!.Context;
        var injected = new InvalidOperationException("Interrupted batch undo");
        SetUndoObserver(database.Coordinator.VersionStore, () => throw injected);

        // Act
        Exception? error;
        try { error = await Record.ExceptionAsync(() => session.ExecuteAsync("INSERT INTO dst SELECT i FROM src").AsTask()); }
        finally { SetUndoObserver(database.Coordinator.VersionStore, null); }

        // Assert
        error.ShouldBeSameAs(injected);
        TransactionCoordinator.IsPartialUndoPending(context).ShouldBeTrue();
        var refusal = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync("COMMIT").AsTask());
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK04009");
        await SetupAsync(session, "ROLLBACK");
        (await ReadAsync(session, "SELECT i FROM dst")).ShouldBeEmpty();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_UndoBatchApplied")]
    private static extern void SetUndoObserver(RecordSpaceVersionStore store, Action? observer);

    [Fact(DisplayName = "Cohesion Test [Sql] - An INSERT whose transaction the host rolls back between two batches leaves no rows, keys or locks")]
    public async Task ExecuteAsync_HostRollback_ShouldKeepNoLock()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("host", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE t(k INT PRIMARY KEY)");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        int batches = 0;
        SqlPlanExecutor.BetweenInsertBatches = async () =>
        {
            if (++batches == 1) { await transaction.RollbackAsync(CancellationToken.None); }
        };

        // Act: the next batch locks its keys before it meets the end.
        Exception? error;
        try { error = await Record.ExceptionAsync(() => session.ExecuteAsync("INSERT INTO t SELECT i FROM generate_series(1,3000) s(i)").AsTask()); }
        finally { SqlPlanExecutor.BetweenInsertBatches = null; }

        // Assert
        error.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem();
        batches.ShouldBe(1);
        await using var other = await database.CreateSessionAsync();
        other.LockTimeout = TimeSpan.FromMilliseconds(500);
        (await ReadAsync(other, "SELECT COUNT(*) FROM t"))[0][0].ShouldBe(0);
        (await other.ExecuteAsync("INSERT INTO t SELECT i FROM generate_series(1,3000) s(i)")).AffectedCount.ShouldBe(3000);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A later journal failure takes INSERT offline and recovery undoes every batch")]
    public async Task ExecuteAsync_JournalFailure_ShouldMatchSingleRowAndRecover()
    {
        // Arrange
        string one = await FailAsync(false);

        // Act
        string many = await FailAsync(true);

        // Assert
        many.ShouldBe(one);

        static async Task<string> FailAsync(bool batched)
        {
            await using var engine = SqlDatabaseEngine.Create("journal-failure", new()
            {
                StorageStrategy = new FaultInjectingJournalSqlStorageStrategy(),
                StatementMemoryBudget = 4096,
                CheckpointInterval = TimeSpan.FromHours(1),
                MaintenanceInterval = TimeSpan.FromHours(1),
            });
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await SetupAsync(session, "CREATE TABLE src(i INT)", "INSERT INTO src VALUES(1),(2),(3)",
                "CREATE TABLE dst(i INT)", "BEGIN");
            var journal = database.DataStorage.WriteAheadJournal;
            if (!batched) { JournalFrames.FillAppendBuffer(journal); }
            int gaps = 0;
            SqlPlanExecutor.BetweenInsertBatches = () =>
            {
                gaps++;
                JournalFrames.FillAppendBuffer(journal);
                return Task.CompletedTask;
            };
            DatabaseOfflineException offline;
            try
            {
                using var failure = FaultInjectingJournalSqlStorageStrategy.FailJournalWrites(1);
                string sql = batched ? "INSERT INTO dst SELECT i FROM src" : "INSERT INTO dst VALUES(1)";
                offline = await Should.ThrowAsync<DatabaseOfflineException>(() => session.ExecuteAsync(sql).AsTask());
                failure.Remaining.ShouldBe(0);
            }
            finally { SqlPlanExecutor.BetweenInsertBatches = null; }
            gaps.ShouldBe(batched ? 1 : 0);
            await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync("COMMIT").AsTask());
            await session.DisposeAsync();
            await database.DisposeAsync();
            var reopened = await engine.OpenDatabaseAsync("db");
            await using var observer = await reopened.CreateSessionAsync();
            (await ReadAsync(observer, "SELECT i FROM dst")).ShouldBeEmpty();
            return offline.Diagnostics.ShouldHaveSingleItem().Code!;
        }
    }
}
