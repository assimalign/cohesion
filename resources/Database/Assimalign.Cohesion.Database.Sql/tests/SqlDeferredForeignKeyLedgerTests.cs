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
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// The deferred foreign key checks of a transaction are entries of its undo ledger.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlDeferredForeignKeyLedgerTests
{
    private const string deferred = " DEFERRABLE INITIALLY DEFERRED";

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred checks: random writes, savepoints, failures and mode changes are refused exactly when an orphan is left")]
    [InlineData(1, IsolationLevel.ReadCommitted, false)]
    [InlineData(2, IsolationLevel.ReadCommitted, true)]
    [InlineData(3, IsolationLevel.Snapshot, false)]
    [InlineData(4, IsolationLevel.Snapshot, true)]
    public async Task CommitAsync_RandomWork_ShouldRefuseExactlyAnOrphan(int seed, IsolationLevel isolation, bool indexed)
    {
        // Arrange: a reference to another table, one to the own table and one that starts immediate.
        const int keys = 6;
        var random = new Random(seed);
        await using var engine = SqlDatabaseEngine.Create("fk-random", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY,k INT,s INT,m INT,v INT," +
            "CONSTRAINT other FOREIGN KEY(k) REFERENCES p(id)" + deferred + ",CONSTRAINT self FOREIGN KEY(s) REFERENCES c(id)" + deferred +
            ",CONSTRAINT late FOREIGN KEY(m) REFERENCES p(id) DEFERRABLE)");
        if (indexed)
        {
            foreach (string column in new[] { "k", "s", "m" }) { await session.ExecuteAsync($"CREATE INDEX c_{column} ON c({column})"); }
        }
        int committed = 0, refused = 0, passed = 0, failed = 0;

        // Act and assert
        for (int round = 0; round < 1_000; round++)
        {
            string before = await DumpAsync();
            await using var transaction = await session.BeginTransactionAsync(isolation, CancellationToken.None);
            var savepoints = new List<string>();
            for (int step = random.Next(1, 14); step > 0; step--)
            {
                switch (random.Next(12))
                {
                    case 0: await TryAsync($"INSERT INTO p VALUES({Key()})"); break;
                    case 1: await TryAsync($"INSERT INTO p VALUES({Key()}),({Key()}),({Key()})"); break;
                    case 2: await TryAsync($"DELETE FROM p WHERE id>={Key()} AND id<{Key()}"); break;
                    case 3: await TryAsync($"UPDATE p SET id={Key()} WHERE id={Key()}"); break;
                    case 4: await TryAsync($"INSERT INTO c VALUES({Key()},{Reference()},{Reference()},{Reference()},0)"); break;
                    case 5: await TryAsync($"INSERT INTO c VALUES({Key()},{Reference()},{Reference()},NULL,0),({Key()},{Reference()},{Reference()},NULL,0)"); break;
                    case 6: await TryAsync($"DELETE FROM c WHERE id>={Key()} AND id<{Key()}"); break;
                    case 7: await TryAsync($"UPDATE c SET {"ksm"[random.Next(3)]}={Reference()} WHERE id={Key()}"); break;
                    case 8: await TryAsync($"UPDATE c SET v=v+1 WHERE id<{Key()}"); break;
                    case 9:
                        savepoints.Add("s" + step);
                        await session.ExecuteAsync("SAVEPOINT s" + step);
                        break;
                    case 10 when savepoints.Count != 0:
                        int target = random.Next(savepoints.Count);
                        bool release = random.Next(3) == 0;
                        await session.ExecuteAsync((release ? "RELEASE " : "ROLLBACK TO ") + savepoints[target]);
                        savepoints.RemoveRange(release ? target : target + 1, savepoints.Count - (release ? target : target + 1));
                        break;
                    default:
                        string[] names = [.. new[] { "other", "self", "late" }.Where(_ => random.Next(2) == 0)];
                        string list = names.Length == 0 ? "ALL" : string.Join(",", names);
                        if (random.Next(2) == 0) { await session.ExecuteAsync($"SET CONSTRAINTS {list} DEFERRED"); }
                        else if (await OrphansAsync(names) == 0)
                        {
                            await session.ExecuteAsync($"SET CONSTRAINTS {list} IMMEDIATE");
                            passed++;
                        }
                        else
                        {
                            await SqlConstraintAssertions.ThrowAsync(async () => await session.ExecuteAsync($"SET CONSTRAINTS {list} IMMEDIATE"));
                            failed++;
                        }
                        break;
                }
            }
            if (await OrphansAsync([]) == 0)
            {
                await transaction.CommitAsync(CancellationToken.None);
                committed++;
            }
            else
            {
                await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(CancellationToken.None));
                (await DumpAsync()).ShouldBe(before);
                refused++;
            }
        }
        new[] { committed, refused, passed, failed }.ShouldAllBe(count => count > 20);

        int Key() => random.Next(keys);
        string Reference() => random.Next(4) == 0 ? "NULL" : Key().ToString();
        // A duplicate key or a check in immediate mode refuses the statement alone.
        async Task TryAsync(string statement) => (await Record.ExceptionAsync(async () => await session.ExecuteAsync(statement)))?
            .ShouldBeAssignableTo<SqlConstraintViolationException>();
        async Task<long> OrphansAsync(string[] names)
        {
            long orphans = 0;
            foreach (var (name, column, parent) in new[] { ("other", "k", "p"), ("self", "s", "c"), ("late", "m", "p") })
            {
                if (names.Length != 0 && !names.Contains(name)) { continue; }
                orphans += Convert.ToInt64((await RowsAsync(session,
                    $"SELECT COUNT(*) FROM c WHERE {column} IS NOT NULL AND NOT EXISTS(SELECT 1 FROM {parent} q WHERE q.id=c.{column})"))[0]);
            }
            return orphans;
        }
        async Task<string> DumpAsync()
            => string.Join(",", await RowsAsync(session, "SELECT id FROM p ORDER BY id")) + ";" +
                string.Join(",", await RowsAsync(session, "SELECT id,k,s,m,v FROM c ORDER BY id"));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred checks: COMMIT finds the one orphan of 200 rows wherever it is")]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(200)]
    public async Task CommitAsync_OneOrphanOfManyRows_ShouldRefuse(int orphan)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fk-many", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE c(k INT,CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(id)" + deferred + ")");
        await session.ExecuteAsync("INSERT INTO p VALUES(1)");
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await session.ExecuteAsync($"INSERT INTO c SELECT CASE WHEN g={orphan} THEN 0 ELSE 1 END FROM generate_series(1,200) g");

        // Act
        var refused = await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(CancellationToken.None));

        // Assert
        refused.ConstraintName.ShouldBe("fk_target");
        (await RowsAsync(session, "SELECT COUNT(*) FROM c")).ShouldBe(new[] { "0" });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred checks: a transaction whose undo spilled finds the checks in the file")]
    [InlineData("parent", null)]
    [InlineData("parent", "CS03039")]
    [InlineData("child", null)]
    [InlineData("child", "CS03039")]
    public async Task CommitAsync_ChecksInTemporaryFile_ShouldValidateThem(string side, string? refusal)
    {
        // Arrange
        using var root = new SpillRoot("");
        await using var engine = SqlDatabaseEngine.Create("fk-spill", new() { RootPath = root.DirectoryPath });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await PrepareSpillAsync(session);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);

        // Act: the check comes before everything that spills.
        await session.ExecuteAsync(side == "parent" ? "DELETE FROM p WHERE id=1" : "INSERT INTO c VALUES(2,3)");
        await SpillAsync(session, root);
        if (refusal is null) { await session.ExecuteAsync(side == "parent" ? "UPDATE c SET k=2" : "INSERT INTO p VALUES(3)"); }

        // Assert
        if (refusal is null)
        {
            await transaction.CommitAsync(CancellationToken.None);
            root.CountFiles().ShouldBe(0);
        }
        else
        {
            (await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(CancellationToken.None))).ConstraintName.ShouldBe("fk_target");
            root.CountFiles().ShouldBe(0);
            (await RowsAsync(session, "SELECT COUNT(*) FROM p JOIN c ON c.k=p.id")).ShouldBe(new[] { "1" });
        }
    }

    [UnixFact(DisplayName = "Cohesion Test [Sql] - Deferred checks: a check whose file is lost fails SET CONSTRAINTS with the code of the temporary space")]
    public async Task ExecuteAsync_CheckInALostFile_ShouldReportTheTemporarySpace()
    {
        // Arrange
        using var root = new SpillRoot("");
        var engine = SqlDatabaseEngine.Create("fk-lost", new() { RootPath = root.DirectoryPath });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await PrepareSpillAsync(session);
        var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO c VALUES(2,2)");
        await SpillAsync(session, root);
        root.LoseFiles();

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("SET CONSTRAINTS ALL IMMEDIATE"));

        // Assert: the transaction stays open, but its undo needs the file as well, so the close reports it.
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK05004");
        transaction.State.ShouldBe(TransactionState.Active);
        await Should.ThrowAsync<AggregateException>(async () => await engine.DisposeAsync());
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Deferred checks: SET CONSTRAINTS IMMEDIATE reads only the checks since the last one that passed")]
    public async Task ExecuteAsync_ModeChangesPerBatch_ShouldReadEachCheckOnce()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fk-batches", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE c(k INT,mark TEXT,CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(id)" + deferred + ")");
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await session.ExecuteAsync("SAVEPOINT start");
        var decoded = new List<int>();
        int rows = 0;

        // Act
        SqlPlanExecutor.RowDecoded = row => { if (row.Length == 2 && row[1] is "fk-batches") { rows++; } };
        try
        {
            foreach (string selection in new[] { "fk_target", "fk_target", "ALL", "ALL", "fk_target" })
            {
                await session.ExecuteAsync("INSERT INTO c SELECT " + decoded.Count + ",'fk-batches' FROM generate_series(1,10) g");
                await session.ExecuteAsync($"INSERT INTO p VALUES({decoded.Count})");
                await SetAsync(selection);
            }
            await session.ExecuteAsync("ROLLBACK TO start");
            await session.ExecuteAsync("INSERT INTO p VALUES(1)");
            await session.ExecuteAsync("INSERT INTO c VALUES(1,'fk-batches')");
            await SetAsync("ALL");
        }
        finally { SqlPlanExecutor.RowDecoded = null; }

        // Assert
        decoded.ShouldBe(new[] { 10, 10, 10, 10, 10, 1 });
        await transaction.CommitAsync(CancellationToken.None);

        async Task SetAsync(string selection)
        {
            rows = 0;
            await session.ExecuteAsync($"SET CONSTRAINTS {selection} IMMEDIATE");
            decoded.Add(rows);
            await session.ExecuteAsync($"SET CONSTRAINTS {selection} DEFERRED");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Deferred checks: a check that passed is not pending again beside an older one of another constraint")]
    public async Task ExecuteAsync_OneOfTwoConstraintsImmediate_ShouldLeaveTheChecksOfTheOther()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fk-two", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE a(k INT,CONSTRAINT fk_a FOREIGN KEY(k) REFERENCES p(id)" + deferred + ")");
        await session.ExecuteAsync("CREATE TABLE b(k INT,CONSTRAINT fk_b FOREIGN KEY(k) REFERENCES p(id)" + deferred + ")");
        await session.ExecuteAsync("INSERT INTO p VALUES(1)");
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO b VALUES(1),(1)");
        await session.ExecuteAsync("INSERT INTO a VALUES(1),(1),(1)");

        // Act
        await session.ExecuteAsync("SET CONSTRAINTS fk_a IMMEDIATE");
        await session.ExecuteAsync("SET CONSTRAINTS fk_a DEFERRED");

        // Assert
        transaction.PendingForeignKeyCount.ShouldBe(2);
        await transaction.CommitAsync(CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred checks: another transaction that changes a child of a removed parent waits, so the check sees the same children")]
    [InlineData("UPDATE c SET v=1")]
    [InlineData("UPDATE c SET k=2")]
    [InlineData("UPDATE c SET k=NULL")]
    [InlineData("DELETE FROM c")]
    [InlineData("INSERT INTO c VALUES(2,1,0)")]
    public async Task CommitAsync_ChildChangedByAnotherTransaction_ShouldWaitForTheRemoval(string change)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fk-children", new());
        var database = await engine.CreateDatabaseAsync("fk-children", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY,k INT,v INT,CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(id) DEFERRABLE)");
        await session.ExecuteAsync("INSERT INTO p VALUES(1),(2)");
        await session.ExecuteAsync("INSERT INTO c VALUES(1,1,0)");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        await session.ExecuteAsync("SET CONSTRAINTS ALL DEFERRED");
        await session.ExecuteAsync("DELETE FROM p WHERE id=1");

        using var waits = new LockWaitListener(database.Name);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        waits.Observed = written => { if (written.EventName == "LockWaitStart") { waiting.TrySetResult(); } };

        // Act
        var changing = other.ExecuteAsync(change).AsTask();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var refused = await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(CancellationToken.None));

        // Assert
        refused.ConstraintName.ShouldBe("fk_target");
        await changing.WaitAsync(TimeSpan.FromSeconds(30));
        (await RowsAsync(session, "SELECT COUNT(*) FROM p")).ShouldBe(new[] { "2" });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred checks: a removed parent whose key has a NULL leaves the children with the same NULL alone")]
    [InlineData("DELETE FROM p")]
    [InlineData("UPDATE p SET a=2,b=2")]
    public async Task CommitAsync_RemovedParentKeyHasNull_ShouldCommit(string removal)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fk-null", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY,a INT,b INT,UNIQUE(a,b))");
        await session.ExecuteAsync("CREATE TABLE c(a INT,b INT,CONSTRAINT fk_target FOREIGN KEY(a,b) REFERENCES p(a,b)" + deferred + ")");
        await session.ExecuteAsync("INSERT INTO p VALUES(1,1,NULL)");
        await session.ExecuteAsync("INSERT INTO c VALUES(1,NULL)");
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);

        // Act
        await session.ExecuteAsync(removal);
        await transaction.CommitAsync(CancellationToken.None);

        // Assert
        (await RowsAsync(session, "SELECT a,b FROM c")).ShouldBe(new[] { "1:null" });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred checks: a statement leaves a check only for a row that needs one")]
    [InlineData("INSERT INTO c VALUES(2,1,0),(3,2,0)", 2)]
    [InlineData("INSERT INTO c VALUES(2,NULL,0)", 0)]
    [InlineData("UPDATE c SET v=1", 1)]
    [InlineData("DELETE FROM c", 0)]
    [InlineData("UPDATE p SET v=1", 0)]
    [InlineData("UPDATE p SET id=id+10", 2)]
    [InlineData("DELETE FROM p", 2)]
    public async Task ExecuteAsync_OneStatement_ShouldLeaveTheNeededChecks(string statement, int expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fk-needed", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY,v INT)");
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY,k INT,v INT,CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(id)" + deferred + ")");
        await session.ExecuteAsync("INSERT INTO p VALUES(1,0),(2,0)");
        await session.ExecuteAsync("INSERT INTO c VALUES(1,1,0)");
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);

        // Act
        await session.ExecuteAsync(statement);

        // Assert
        transaction.PendingForeignKeyCount.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred checks: a removed parent is checked by the action of the statement that removed it")]
    [InlineData(" ON UPDATE CASCADE", "DELETE FROM p")]
    [InlineData(" ON DELETE CASCADE", "UPDATE p SET id=9")]
    public async Task CommitAsync_OtherStatementHasAnAction_ShouldRefuse(string action, string removal)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fk-actions", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE c(k INT,CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(id)" + action + deferred + ")");
        await session.ExecuteAsync("INSERT INTO p VALUES(1)");
        await session.ExecuteAsync("INSERT INTO c VALUES(1)");
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);

        // Act
        await session.ExecuteAsync(removal);
        var refused = await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(CancellationToken.None));

        // Assert
        refused.ConstraintName.ShouldBe("fk_target");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Deferred checks: a rollback from another thread waits until SET CONSTRAINTS has read the rows, and takes every row back")]
    public async Task ExecuteAsync_RollbackWhileTheChecksAreRead_ShouldWaitAndUndoEverything()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fk-ended", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY,k INT,mark TEXT,CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(id)" + deferred + ")");
        await session.ExecuteAsync("INSERT INTO p VALUES(1)");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO c SELECT g,1,'fk-ended' FROM generate_series(1,200) g");
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();

        // Act
        Task statement, rollback;
        bool endedDuringTheRead;
        SqlPlanExecutor.RowDecoded = row =>
        {
            if (row.Length == 3 && row[2] is "fk-ended" && reading.TrySetResult()) { release.Wait(TimeSpan.FromSeconds(30)); }
        };
        try
        {
            statement = Task.Run(async () => await session.ExecuteAsync("SET CONSTRAINTS ALL IMMEDIATE"));
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));
            rollback = Task.Run(async () => await transaction.RollbackAsync());
            endedDuringTheRead = await Task.WhenAny(rollback, Task.Delay(200)) == rollback;
        }
        finally
        {
            release.Set();
            SqlPlanExecutor.RowDecoded = null;
        }
        var failure = await Record.ExceptionAsync(() => statement.WaitAsync(TimeSpan.FromSeconds(30)));
        await rollback.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        endedDuringTheRead.ShouldBeFalse();
        failure.ShouldBeOfType<DatabaseTransactionAbortedException>();
        (await RowsAsync(other, "SELECT COUNT(*) FROM c")).ShouldBe(new[] { "0" });
        await other.ExecuteAsync("INSERT INTO c SELECT g,1,'again' FROM generate_series(1,200) g");
        (await RowsAsync(other, "SELECT COUNT(*) FROM c")).ShouldBe(new[] { "200" });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred checks: a table that another session changes after ROLLBACK TO is checked in its new form")]
    [InlineData("ALTER TABLE c ALTER COLUMN v TYPE BIGINT", "INSERT INTO c(id,k,v) VALUES(2,1,0)", true)]
    [InlineData("ALTER TABLE c ALTER COLUMN v TYPE BIGINT", "INSERT INTO c(id,k,v) VALUES(2,9,0)", false)]
    [InlineData("ALTER TABLE c ADD COLUMN n INT GENERATED ALWAYS AS IDENTITY", "INSERT INTO c(id,k,v) VALUES(2,1,0)", true)]
    [InlineData("TRUNCATE TABLE c", "INSERT INTO c(id,k,v) VALUES(2,1,0)", true)]
    [InlineData("TRUNCATE TABLE c", "INSERT INTO c(id,k,v) VALUES(2,9,0)", false)]
    [InlineData("ALTER TABLE p ALTER COLUMN v TYPE BIGINT", "INSERT INTO c(id,k,v) VALUES(2,1,0)", true)]
    [InlineData("ALTER TABLE p ALTER COLUMN v TYPE BIGINT", "DELETE FROM p WHERE id=2", true)]
    [InlineData("ALTER TABLE p ALTER COLUMN v TYPE BIGINT", "DELETE FROM p WHERE id=1", false)]
    public async Task CommitAsync_TableChangedAfterRollbackTo_ShouldCheckTheNewForm(string change, string write, bool valid)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fk-changed", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY,v INT)");
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY,k INT,v INT,CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(id)" + deferred + ")");
        await session.ExecuteAsync("INSERT INTO p VALUES(1,0),(2,0)");
        await session.ExecuteAsync("INSERT INTO c VALUES(1,1,0)");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        await session.ExecuteAsync("SAVEPOINT start");
        await session.ExecuteAsync("INSERT INTO c(id,k,v) VALUES(5,1,0)");
        await session.ExecuteAsync("DELETE FROM p WHERE id=2");
        await session.ExecuteAsync("ROLLBACK TO start");

        // Act
        await other.ExecuteAsync(change);
        await session.ExecuteAsync(write);

        // Assert
        if (valid) { await transaction.CommitAsync(CancellationToken.None); }
        else
        {
            (await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(CancellationToken.None)))
                .ConstraintName.ShouldBe("fk_target");
        }
    }

    // Large keys of a table without a foreign key push the oldest entries of the ledger out of memory.
    private static async Task PrepareSpillAsync(SqlDatabaseSession session)
    {
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY,k INT,CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(id)" + deferred + ")");
        await session.ExecuteAsync("CREATE TABLE items(k INT PRIMARY KEY,t TEXT)");
        for (int i = 0; i < 4; i++) { await session.ExecuteAsync($"CREATE INDEX i{i} ON items(t{(i % 2 == 0 ? "" : " DESC")}" + (i < 2 ? ")" : ",k)")); }
        await session.ExecuteAsync("INSERT INTO items VALUES " + string.Join(",", Enumerable.Range(0, 1000).Select(k => $"({k},'{new string('x', 900)}')")));
        await session.ExecuteAsync("INSERT INTO p VALUES(1),(2)");
        await session.ExecuteAsync("INSERT INTO c VALUES(1,1)");
    }

    private static async Task SpillAsync(SqlDatabaseSession session, SpillRoot root)
    {
        for (int round = 0; root.CountFiles() == 0; round++)
        {
            round.ShouldBeLessThan(40);
            await session.ExecuteAsync($"UPDATE items SET t='{round:D3}' || SUBSTRING(t FROM 4)");
        }
    }

    private static async Task<List<string>> RowsAsync(SqlDatabaseSession session, string query)
    {
        var rows = new List<string>();
        await using var result = (await session.ExecuteAsync(query)).ShouldBeAssignableTo<DatabaseResultSet>();
        await foreach (var row in result.GetRowsAsync())
        {
            rows.Add(string.Join(":", Enumerable.Range(0, row.FieldCount).Select(i => row.GetValue(i)?.ToString() ?? "null")));
        }
        return rows;
    }
}
