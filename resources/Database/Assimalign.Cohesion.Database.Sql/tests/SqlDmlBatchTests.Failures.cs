using System;
using System.Linq;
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

public sealed partial class SqlDmlBatchTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE batches: Should undo the whole statement and nothing else when a batch fails")]
    [InlineData("null", "CS03024")]
    [InlineData("check", "CS03038")]
    [InlineData("unique", "CS03037")]
    [InlineData("parent", "CS03039")]
    [InlineData("conversion", "CS02022")]
    [InlineData("division", "CS02001")]
    [InlineData("cancel", null)]
    [InlineData("lock", "CS04044")]
    public async Task ExecuteAsync_FailedUpdateBatch_ShouldUndoWholeStatement(string failure, string? code)
    {
        // Rows of four columns fill a batch of four. The first, a middle and the last batch fail.
        foreach (bool transaction in new[] { false, true })
        {
            foreach (int position in new[] { 2, 26, 32 })
            {
                // Arrange
                await using var engine = SqlDatabaseEngine.Create("fail", new() { StatementMemoryBudget = fourRowBudget });
                var database = await engine.CreateDatabaseAsync("db");
                await using var session = await database.CreateSessionAsync();
                await using var other = await database.CreateSessionAsync();
                await SetupAsync(session, "CREATE TABLE parent(i INT PRIMARY KEY)", "INSERT INTO parent SELECT i FROM generate_series(-1,200) s(i)",
                    "CREATE TABLE dst(i INT PRIMARY KEY,v INT NOT NULL UNIQUE REFERENCES parent(i),d INT REFERENCES parent(i) DEFERRABLE INITIALLY DEFERRED," +
                    "n INT,CHECK(v>=0))", "CREATE INDEX by_n ON dst(n)",
                    "INSERT INTO dst SELECT i,i,i,i FROM generate_series(1,32) s(i)", "INSERT INTO dst VALUES(1000,99,1,1000)", "CREATE TABLE prior(i INT)");
                if (transaction)
                { await SetupAsync(session, "BEGIN", "INSERT INTO prior VALUES(7)", "UPDATE dst SET n=n+5 WHERE i<=8", "SAVEPOINT before_update"); }
                if (failure == "lock")
                {
                    // Another transaction holds the unique key that the row moves to.
                    await SetupAsync(other, "BEGIN", $"INSERT INTO dst VALUES({position + 2000},{position + 100},1,1)");
                    session.LockTimeout = TimeSpan.FromMilliseconds(100);
                }
                string value = failure switch
                {
                    "null" => "NULL",
                    "check" => "-1",
                    "unique" => "99",
                    "parent" => "201",
                    "conversion" => "CAST('x' || i AS INT)",
                    "division" => $"i/(i-{position})",
                    _ => "v+100",
                };
                string update = $"UPDATE dst SET v=CASE WHEN i={position} THEN {value} ELSE v+100 END,d=d+1,n=n+1 WHERE i<=32";
                string before = await StateAsync(session);
                int pending = session.CurrentTransaction?.PendingForeignKeyCount ?? 0;
                // The search meets the rows in this order.
                int[][] order = await ReadAsync(session, "SELECT i,v,d,n FROM dst WHERE i<=32");
                int failing = Array.FindIndex(order, row => row[0] == position) / 4;
                using var cancellation = new CancellationTokenSource();
                int batches = 0;
                SqlPlanExecutor.BetweenDmlBatches = () => { batches++; return Task.CompletedTask; };
                if (failure == "cancel")
                {
                    int seen = 0;
                    // The search meets the row once, and its batch reads it again.
                    SqlPlanExecutor.RowDecoded = row => { if (row.Length == 4 && Equals(row[0], position) && ++seen == 2) { cancellation.Cancel(); } };
                }

                // Act
                Exception? error;
                try { error = await Record.ExceptionAsync(() => session.ExecuteAsync(update, cancellationToken: cancellation.Token).AsTask()); }
                finally
                {
                    SqlPlanExecutor.BetweenDmlBatches = null;
                    SqlPlanExecutor.RowDecoded = null;
                    session.LockTimeout = TimeSpan.Zero;
                    if (other.CurrentTransaction is not null) { await other.ExecuteAsync("ROLLBACK"); }
                }

                // Assert
                if (code is null) { error.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>(); }
                else { error.ShouldBeAssignableTo<DatabaseException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code); }
                // The new unique keys come after the rows, so a duplicate shows after the eight batches of rows.
                batches.ShouldBe((failure == "unique" ? 8 : 0) + failing);
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
                (session.CurrentTransaction is not null).ShouldBe(transaction);
                (await StateAsync(session)).ShouldBe(before);
                await VerifyKeysAsync(session);
                const string corrected = "UPDATE dst SET v=v+100,d=d+1,n=n+1 WHERE i<=32";
                if (transaction)
                {
                    session.CurrentTransaction!.PendingForeignKeyCount.ShouldBe(pending);
                    (await session.ExecuteAsync(corrected)).AffectedCount.ShouldBe(32);
                    await SetupAsync(session, "ROLLBACK TO before_update", "COMMIT");
                    (await StateAsync(other)).ShouldBe(before);
                    (await ReadAsync(other, "SELECT i FROM prior")).ShouldBe(new int[][] { [7] });
                }
                // Neither a row nor a key stays locked.
                other.LockTimeout = TimeSpan.FromMilliseconds(500);
                (await other.ExecuteAsync(corrected)).AffectedCount.ShouldBe(32);
                (await ReadAsync(session, "SELECT MIN(v),MAX(v),MIN(d) FROM dst WHERE i<=32")).ShouldBe(new int[][] { [101, 132, 2] });
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DELETE batches: Should put every row and lock back when a later batch may not delete its row")]
    public async Task ExecuteAsync_FailedDeleteBatch_ShouldUndoWholeStatement()
    {
        foreach (bool transaction in new[] { false, true })
        {
            // Arrange
            await using var engine = SqlDatabaseEngine.Create("fail", new() { StatementMemoryBudget = fourRowBudget });
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await using var other = await database.CreateSessionAsync();
            await SetupAsync(session, "CREATE TABLE dst(i INT PRIMARY KEY,v INT UNIQUE,d INT,n INT)", "CREATE INDEX by_n ON dst(n)",
                "INSERT INTO dst SELECT i,i,i,i FROM generate_series(1,32) s(i)", "CREATE TABLE child(i INT REFERENCES dst(i))", "INSERT INTO child VALUES(27)");
            if (transaction) { await SetupAsync(session, "BEGIN", "UPDATE dst SET n=n+1 WHERE i=5"); }
            string before = await StateAsync(session);
            int batches = 0;
            SqlPlanExecutor.BetweenDmlBatches = () => { batches++; return Task.CompletedTask; };

            // Act
            DatabaseException failure;
            try { failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync("DELETE FROM dst").AsTask()); }
            finally { SqlPlanExecutor.BetweenDmlBatches = null; }

            // Assert
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03039");
            batches.ShouldBe(6);
            (await StateAsync(session)).ShouldBe(before);
            await VerifyKeysAsync(session);
            // Also inside the transaction the rows of the failed statement are free again.
            other.LockTimeout = TimeSpan.FromMilliseconds(500);
            (await other.ExecuteAsync("DELETE FROM dst WHERE i<>27 AND i<>5")).AffectedCount.ShouldBe(30);
            if (transaction) { await SetupAsync(session, "COMMIT"); }
            (await ReadAsync(other, "SELECT i,n FROM dst ORDER BY i")).ShouldBe(new int[][] { [5, transaction ? 6 : 5], [27, 27] });
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DELETE batches: Should put every row back when the snapshot still shows a child of a later row")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_LostChildOfLaterRow_ShouldUndoWholeStatement(bool isIndexed)
    {
        // Arrange: another transaction deletes the child, and the snapshot goes on showing it.
        await using var engine = SqlDatabaseEngine.Create("fail", new() { StatementMemoryBudget = fourRowBudget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(i INT PRIMARY KEY,v INT UNIQUE,d INT,n INT)", "CREATE INDEX by_n ON dst(n)",
            "INSERT INTO dst SELECT i,i,i,i FROM generate_series(1,32) s(i)", "CREATE TABLE child(i INT REFERENCES dst(i))", "INSERT INTO child VALUES(27)");
        if (isIndexed) { await SetupAsync(session, "CREATE INDEX by_parent ON child(i)"); }
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
        string before = await StateAsync(session);
        await SetupAsync(other, "DELETE FROM child");
        int batches = 0;
        SqlPlanExecutor.BetweenDmlBatches = () => { batches++; return Task.CompletedTask; };

        // Act
        DatabaseException conflict;
        try { conflict = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync("DELETE FROM dst").AsTask()); }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert
        conflict.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04005");
        batches.ShouldBe(6);
        transaction.State.ShouldBe(TransactionState.Active);
        (await StateAsync(session)).ShouldBe(before);
        await VerifyKeysAsync(session);
        await transaction.RollbackAsync();
        (await session.ExecuteAsync("DELETE FROM dst")).AffectedCount.ShouldBe(32);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should refuse COMMIT while the undo of a batch is not complete")]
    [InlineData("UPDATE dst SET i=i+1")]
    [InlineData("DELETE FROM dst")]
    public async Task ExecuteAsync_FailedUndo_ShouldFenceCommit(string statement)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("undo", new() { StatementMemoryBudget = fourRowBudget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(i INT)", $"INSERT INTO dst VALUES{Rows(24)}", "BEGIN");
        var context = session.CurrentTransaction!.Context;
        var injected = new InvalidOperationException("Interrupted batch undo");
        int batches = 0;
        SqlPlanExecutor.BetweenDmlBatches = () => ++batches == 2 ? throw new InvalidOperationException("Interrupted batch") : Task.CompletedTask;
        SetUndoObserver(database.Coordinator.VersionStore, () => throw injected);

        // Act
        Exception? error;
        try { error = await Record.ExceptionAsync(() => session.ExecuteAsync(statement).AsTask()); }
        finally
        {
            SetUndoObserver(database.Coordinator.VersionStore, null);
            SqlPlanExecutor.BetweenDmlBatches = null;
        }

        // Assert
        error.ShouldBeSameAs(injected);
        TransactionCoordinator.IsPartialUndoPending(context).ShouldBeTrue();
        var refusal = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync("COMMIT").AsTask());
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK04009");
        await SetupAsync(session, "ROLLBACK");
        (await ReadAsync(session, "SELECT COUNT(*),SUM(i),MAX(i) FROM dst")).ShouldBe(new int[][] { [24, 300, 24] });
        (await session.ExecuteAsync(statement)).AffectedCount.ShouldBe(24);
    }

    private static string Rows(int count) => string.Join(',', Enumerable.Range(1, count).Select(row => $"({row})"));

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_UndoBatchApplied")]
    private static extern void SetUndoObserver(RecordSpaceVersionStore store, Action? observer);

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should go offline with a failing journal and come back without any batch")]
    [InlineData("UPDATE dst SET i=i+100")]
    [InlineData("DELETE FROM dst")]
    public async Task ExecuteAsync_JournalFailure_ShouldRecoverEveryRow(string statement)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("journal-failure", new()
        {
            StorageStrategy = new FaultInjectingJournalSqlStorageStrategy(),
            StatementMemoryBudget = fourRowBudget,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(i INT UNIQUE)", $"INSERT INTO dst VALUES{Rows(24)}", "BEGIN");
        int batches = 0;
        SqlPlanExecutor.BetweenDmlBatches = () =>
        {
            batches++;
            JournalFrames.FillAppendBuffer(database.DataStorage.WriteAheadJournal);
            return Task.CompletedTask;
        };

        // Act
        try
        {
            using var failure = FaultInjectingJournalSqlStorageStrategy.FailJournalWrites(1);
            await Should.ThrowAsync<DatabaseOfflineException>(() => session.ExecuteAsync(statement).AsTask());
            failure.Remaining.ShouldBe(0);
        }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert
        batches.ShouldBe(1);
        await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync("COMMIT").AsTask());
        await session.DisposeAsync();
        await database.DisposeAsync();
        var reopened = await engine.OpenDatabaseAsync("db");
        await using var observer = await reopened.CreateSessionAsync();
        (await ReadAsync(observer, "SELECT COUNT(*),SUM(i),MAX(i) FROM dst")).ShouldBe(new int[][] { [24, 300, 24] });
        (await ReadAsync(observer, "SELECT i FROM dst WHERE i=2")).ShouldBe(new int[][] { [2] });
        (await ReadAsync(observer, "SELECT i FROM dst WHERE i=101")).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should end quietly when the host rolls the transaction back between two batches")]
    [InlineData("UPDATE t SET a=a+1")]
    [InlineData("DELETE FROM t")]
    public async Task ExecuteAsync_HostRollback_ShouldLeaveTheRows(string statement)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("host", new() { StatementMemoryBudget = fourRowBudget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, _setup);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        int batches = 0;
        SqlPlanExecutor.BetweenDmlBatches = async () =>
        {
            if (++batches == 2) { await transaction.RollbackAsync(CancellationToken.None); }
        };

        // Act
        Exception? error;
        try { error = await Record.ExceptionAsync(() => session.ExecuteAsync(statement).AsTask()); }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert
        error.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04005");
        batches.ShouldBe(2);
        await using var other = await database.CreateSessionAsync();
        other.LockTimeout = TimeSpan.FromMilliseconds(500);
        (await ReadAsync(other, "SELECT COUNT(*),SUM(a),MAX(a) FROM t")).ShouldBe(new int[][] { [12, 78, 12] });
        (await other.ExecuteAsync(statement)).AffectedCount.ShouldBe(12);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should keep no lock when the host rolls the transaction back during the search")]
    [InlineData("UPDATE t SET b=b+1 WHERE ends(k)", fourRowBudget)]
    [InlineData("UPDATE t SET b=b+1 WHERE ends(k)", largeBudget)]
    [InlineData("DELETE FROM t WHERE ends(k)", fourRowBudget)]
    [InlineData("DELETE FROM t WHERE ends(k)", largeBudget)]
    public async Task ExecuteAsync_HostRollbackInSearch_ShouldKeepNoLock(string statement, int budget)
    {
        // Arrange: the search meets every row, and its last call ends the transaction before the first lock.
        DatabaseTransaction? ending = null;
        var builder = SqlDatabaseEngine.CreateBuilder("search");
        builder.Options.StatementMemoryBudget = budget;
        builder.Functions.Add(SqlScalarFunction.Create("ends", (int key) =>
        {
            if (key == 12 && Interlocked.Exchange(ref ending, null) is { } transaction)
            { Task.Run(() => transaction.RollbackAsync(CancellationToken.None).AsTask()).GetAwaiter().GetResult(); }
            return true;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, _setup);
        await using var open = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        ending = open;

        // Act
        var error = await Record.ExceptionAsync(() => session.ExecuteAsync(statement).AsTask());

        // Assert
        ending.ShouldBeNull();
        // The savepoint of the batches finds the end before any lock does.
        error.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code
            .ShouldBe(budget == fourRowBudget ? "CK04005" : "CS04005");
        await using var other = await database.CreateSessionAsync();
        other.LockTimeout = TimeSpan.FromMilliseconds(500);
        (await ReadAsync(other, "SELECT COUNT(*),SUM(b) FROM t")).ShouldBe(new int[][] { [12, 6] });
        (await other.ExecuteAsync(statement)).AffectedCount.ShouldBe(12);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should leave no savepoint in the transaction")]
    [InlineData("UPDATE t SET b=b+1", false)]
    [InlineData("UPDATE t SET b=1/(k-12)", true)]
    [InlineData("DELETE FROM t", false)]
    public async Task ExecuteAsync_InTransaction_ShouldLeaveNoSavepoint(string statement, bool fails)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("savepoint", new() { StatementMemoryBudget = fourRowBudget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, _setup);
        await SetupAsync(session, "BEGIN");
        var context = session.CurrentTransaction!.Context;
        int batches = 0;
        SqlPlanExecutor.BetweenDmlBatches = () => { batches++; return Task.CompletedTask; };

        // Act
        Exception? error;
        try { error = await Record.ExceptionAsync(() => session.ExecuteAsync(statement).AsTask()); }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert: the coordinator refuses this call while a savepoint is open.
        (error is not null).ShouldBe(fails);
        batches.ShouldBeGreaterThan(0);
        Should.NotThrow(() => database.Coordinator.ReplaceIsolationLevel(context, context.IsolationLevel));
        await SetupAsync(session, "ROLLBACK");
        (await ReadAsync(session, "SELECT COUNT(*) FROM t"))[0][0].ShouldBe(12);
    }

    private static async Task<string> StateAsync(SqlDatabaseSession session)
        => string.Join(' ', Array.ConvertAll(await ReadAsync(session, "SELECT i,v,d,n FROM dst ORDER BY i"), static row => string.Join(':', row)));

    // Every index leads to the one row that has the key.
    private static async Task VerifyKeysAsync(SqlDatabaseSession session)
    {
        foreach (int[] row in await ReadAsync(session, "SELECT i,v,n FROM dst"))
        {
            (await ReadAsync(session, $"SELECT i FROM dst WHERE i={row[0]}")).ShouldBe(new int[][] { [row[0]] });
            (await ReadAsync(session, $"SELECT i FROM dst WHERE v={row[1]}")).ShouldBe(new int[][] { [row[0]] });
            session.LastStatementMetrics!.AccessPath.ShouldStartWith("seek:", Case.Sensitive);
            (await ReadAsync(session, $"SELECT COUNT(*) FROM dst WHERE n={row[2]} AND i={row[0]}"))[0][0].ShouldBe(1);
        }
        (await ReadAsync(session, "SELECT COUNT(*) FROM dst WHERE v>=101 AND v<=132"))[0][0].ShouldBe(0);
    }
}
