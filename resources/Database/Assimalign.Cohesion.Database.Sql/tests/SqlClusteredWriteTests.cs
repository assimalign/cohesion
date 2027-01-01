using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlClusteredWriteTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Repeated writes retain the number, version steps and the right entries across savepoints")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaceAsync_MovingBack_ShouldRestoreVersions(bool commit)
    {
        await using var engine = SqlDatabaseEngine.Create("versions", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await using var reader = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,a INT UNIQUE,v TEXT COLLATE case_insensitive,n INT)");
        await Execute(s, "CREATE INDEX inc ON t(a) INCLUDE(v)");
        await Execute(s, "INSERT INTO t VALUES(1,2,'a',0)");
        var table = db.Catalog.Tables.Single();
        var main = table.ClusteredIndex!.Name;
        string other = db.Catalog.GetIndexes(table.ObjectId).Single(x => !x.IsClustered && x.Name != "inc").Name;
        await using var older = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        await using (var tx = await s.BeginTransactionAsync())
        {
            await Execute(s, "UPDATE t SET n=n+1");
            long start = 0;
            var effects = new (BTreeEntryUndo Index, ulong Row, long Position)[1];
            db.Coordinator.VersionStore.ReadIndexEntriesCreated(tx.Context.Sequence, ref start, effects.AsSpan()).ShouldBe(1);
            effects[0].Position.ShouldBeGreaterThan(0);
            await Execute(s, "UPDATE t SET v='A'");
            (await Versions(other)).Count.ShouldBe(1);
            (await Versions("inc")).Count.ShouldBe(2);
            await Execute(s, "SAVEPOINT a");
            await Execute(s, "UPDATE t SET k=7");
            await Execute(s, "UPDATE t SET k=1");
            await Execute(s, "UPDATE t SET n=n+1");
            var versions = await Versions(main);
            versions.Where(x => x.Writer == tx.Context.Sequence).Select(x => x.Step).Order().ShouldBe([0u, 1u, 2u, 3u, 4u]);
            (await Versions(other)).Count.ShouldBe(3);
            (await Versions("inc")).Count.ShouldBe(4);
            (await Rows(s, "SELECT k,v FROM t WHERE a=2")).Single().ShouldBe([1, "A"]);
            await Execute(s, "ROLLBACK TO SAVEPOINT a");
            (await Rows(s, "SELECT * FROM t")).Single().ShouldBe([1, 2, "A", 1]);
            await Execute(s, "UPDATE t SET k=3");
            await Execute(s, "UPDATE t SET k=1");
            if (commit) { await tx.CommitAsync(); } else { await tx.RollbackAsync(); }
        }
        await Execute(s, "CREATE INDEX built ON t(a) INCLUDE(n)");
        (await Versions("built")).Count.ShouldBe(commit ? 5 : 1);
        (await Rows(reader, "SELECT k,n FROM t WHERE a=2")).Single().ShouldBe([1, 0]);
        await using (var tx = await s.BeginTransactionAsync())
        {
            await Execute(s, "UPDATE t SET n=42 WHERE a=2");
            (await Rows(s, "SELECT n FROM t WHERE a=2")).Single()[0].ShouldBe(42);
            await tx.RollbackAsync();
        }
        (await Rows(s, "SELECT n FROM t WHERE a=2")).Single()[0].ShouldBe(commit ? 1 : 0);
        for (int i = 0; i < 30; i++) { await Execute(s, "UPDATE t SET n=n+1"); }
        db.Coordinator.RunVersionPurgePass(CancellationToken.None);
        (await Versions("built")).Count.ShouldBeGreaterThan(30);
        await older.RollbackAsync();
        db.Coordinator.RunVersionPurgePass(CancellationToken.None);
        foreach (var index in db.Catalog.GetIndexes(table.ObjectId)) { (await Versions(index.Name)).Count.ShouldBe(1); }

        async Task<List<BTreeEntryVersion>> Versions(string name)
        {
            db.IndexManager.TryGetIndex(table.ObjectId, name, out var index).ShouldBeTrue();
            var result = new List<BTreeEntryVersion>();
            int live = 0;
            await using var cursor = index.OpenVersionCursor(IndexKeyRange.All);
            while (await cursor.MoveNextAsync())
            {
                cursor.CurrentEntryReference.ShouldBe(1UL);
                result.Add(cursor.CurrentVersion);
                if (cursor.CurrentDeleter == TransactionSequence.None) { live++; }
            }
            live.ShouldBe(1);
            return result;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Unique shifts across batches check the final set and undo late duplicates")]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task UpdateAsync_ShiftKeysAcrossBatches_ShouldCheckFinalKeys(int direction)
    {
        await using var pair = await SqlTablePair.CreateAsync(65536);
        await pair.RunAsync("CREATE TABLE t(k INT PRIMARY KEY {storage},v INT UNIQUE,n INT)");
        await pair.RunAsync("CREATE INDEX partial_key ON t(n) WHERE n>0");
        await pair.RunAsync("INSERT INTO t SELECT i,i,i FROM generate_series(1,180) g(i)");
        await pair.ChangeAsync($"UPDATE t SET k=k+({direction}),v=v+({direction})");
        await pair.CompareAsync("SELECT * FROM t ORDER BY k");
        await pair.CompareAsync("SELECT k,v FROM t WHERE n>0 ORDER BY n");
        await pair.RunAsync($"UPDATE t SET k=CASE WHEN n=180 THEN 179 ELSE n END", "CS03037");
        await pair.CompareAsync("SELECT * FROM t ORDER BY k");
        await pair.ChangeAsync("DELETE FROM t WHERE n<=120");
        await pair.CompareAsync("SELECT * FROM t ORDER BY v");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A late unique check sees an ended key in the fixed snapshot")]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task UpdateAsync_FreedKeyInSnapshot_ShouldConflict(int direction)
    {
        await using var engine = SqlDatabaseEngine.Create("fixed", new() { StatementMemoryBudget = 65536 });
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await using var other = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,v INT)");
        await Execute(s, "INSERT INTO t SELECT i,i FROM generate_series(1,22) g(i)");
        await using var held = await s.BeginTransactionAsync(IsolationLevel.Snapshot);
        int freed = direction == 1 ? 22 : 1;
        await Execute(other, $"DELETE FROM t WHERE k={freed}");
        await Refuses(s, $"UPDATE t SET k=k+({direction}) WHERE v<>{freed}", "CS04005");
        await held.RollbackAsync();
        var range = (await Rows(other, "SELECT MIN(k),MAX(k) FROM t")).Single();
        range[0].ShouldBe(direction == 1 ? 1 : 2);
        range[1].ShouldBe(direction == 1 ? 21 : 22);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Moved, ended, nullable and surviving children are checked from the undo ledger")]
    public async Task DeferredAsync_MovedRows_ShouldUseTheLiveKey()
    {
        await using var pair = await SqlTablePair.CreateAsync(131072);
        await pair.RunAsync("CREATE TABLE p(k INT PRIMARY KEY {storage},v TEXT COLLATE case_insensitive UNIQUE)");
        await pair.RunAsync("CREATE TABLE c(k INT PRIMARY KEY {storage},p TEXT COLLATE case_insensitive REFERENCES p(v) DEFERRABLE INITIALLY DEFERRED)");
        await pair.RunAsync("INSERT INTO p VALUES(1,'One')");
        await pair.RunAsync("BEGIN");
        await pair.RunAsync("INSERT INTO c SELECT i,'two' FROM generate_series(1,170) g(i)");
        await pair.RunAsync("DELETE FROM c WHERE k>100");
        await pair.RunAsync("UPDATE c SET k=k+300,p='one' WHERE k<51");
        await pair.RunAsync("UPDATE c SET p=NULL WHERE k<=100");
        await pair.RunAsync("SET CONSTRAINTS ALL IMMEDIATE");
        await pair.RunAsync("COMMIT");
        await pair.RunAsync("BEGIN");
        await pair.RunAsync("UPDATE p SET v='two'");
        await pair.RunAsync("SET CONSTRAINTS ALL IMMEDIATE", "CS03039");
        await pair.RunAsync("ROLLBACK");
        await pair.RunAsync("BEGIN");
        await pair.RunAsync("DELETE FROM p");
        await pair.RunAsync("INSERT INTO p VALUES(2,'ONE')");
        await pair.RunAsync("COMMIT");
        await pair.CompareAsync("SELECT * FROM c ORDER BY k");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An unchanged pointer survives replacement, growth and rollback")]
    public async Task UpdateAsync_Overflow_ShouldRetainOnlyUsedChunks()
    {
        await using var pair = await SqlTablePair.CreateAsync();
        await pair.RunAsync("CREATE TABLE t(k INT PRIMARY KEY {storage},a TEXT,b TEXT)");
        await pair.RunAsync($"INSERT INTO t VALUES(1,'{new string('a', 9600)}','{new string('b', 3100)}')");
        await pair.RunAsync("BEGIN");
        await pair.RunAsync("UPDATE t SET k=2");
        await pair.CompareAsync("SELECT * FROM t");
        await pair.RunAsync("SAVEPOINT p");
        await pair.RunAsync($"UPDATE t SET a='{new string('x', 3000)}'");
        await pair.RunAsync($"UPDATE t SET b='{new string('y', 12000)}'");
        await pair.CompareAsync("SELECT * FROM t");
        await pair.RunAsync("ROLLBACK TO SAVEPOINT p");
        await pair.RunAsync("COMMIT");
        await pair.CompareAsync("SELECT * FROM t");
        await pair.ChangeAsync("DELETE FROM t");
        await pair.CompareAsync("SELECT * FROM t");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Crash recovery agrees through the main and secondary trees after every durable write")]
    [InlineData("UPDATE t SET n=2", "1,1,2")]
    [InlineData("UPDATE t SET k=2,v=3", "2,3,1")]
    [InlineData("DELETE FROM t", "")]
    [InlineData("MERGE INTO t USING s ON t.k=s.k WHEN MATCHED THEN UPDATE SET v=s.v", "1,2,1")]
    [InlineData("INSERT INTO t VALUES(1,2,3) ON CONFLICT(k) DO UPDATE SET v=2,n=3", "1,2,3")]
    public async Task ReopenAsync_AllBoundaries_ShouldRecoverBothTrees(string command, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy();
        CrashCaptureSqlStorageStrategy.CrashPointRecorder cuts;
        await using (var engine = SqlDatabaseEngine.Create("changes", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db", token);
            await using var session = await db.CreateSessionAsync(token);
            await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,v INT,n INT)");
            await Execute(session, "CREATE INDEX secondary ON t(v) INCLUDE(n)");
            await Execute(session, "INSERT INTO t VALUES(1,1,1)");
            await Execute(session, "CREATE TABLE s(k INT,v INT)");
            await Execute(session, "INSERT INTO s VALUES(1,2)");
            db.CheckpointDataStorage(token);
            using (cuts = storage.RecordCrashPoints())
            {
                cuts.Capture();
                await Execute(session, command);
                db.CheckpointDataStorage(token);
                await using var unfinished = await session.BeginTransactionAsync(token);
                await Execute(session, "INSERT INTO t VALUES(8,8,8)");
                await Execute(session, "UPDATE t SET n=99,v=77,k=k+10");
                db.CheckpointDataStorage(token);
                cuts.Capture();
            }
        }
        var states = new HashSet<string>();
        for (int i = 0; i < cuts.Count; i++)
        {
            await using var restart = SqlDatabaseEngine.Create("restart", new() { StorageStrategy = cuts.Open(i) });
            var db = await restart.OpenDatabaseAsync("db", token);
            await using var session = await db.CreateSessionAsync(token);
            string main = string.Join(";", (await Rows(session, "SELECT * FROM t ORDER BY k")).Select(row => string.Join(",", row)));
            string index = string.Join(";", (await Rows(session, "SELECT k,v,n FROM t WHERE v>0 ORDER BY v")).Select(row => string.Join(",", row)));
            index.ShouldBe(main);
            states.Add(main);
            var table = db.Catalog.Tables.Single(t => t.Name == "t");
            foreach (var metadata in db.Catalog.GetIndexes(table.ObjectId))
            {
                db.IndexManager.TryGetIndex(table.ObjectId, metadata.Name, out var tree).ShouldBeTrue();
                await using var entries = tree.OpenVersionCursor(IndexKeyRange.All);
                int live = 0;
                while (await entries.MoveNextAsync(token))
                {
                    if (entries.CurrentDeleter != TransactionSequence.None) { continue; }
                    entries.CurrentEntryReference.ShouldBe(1UL);
                    live++;
                }
                live.ShouldBe(main.Length == 0 ? 0 : 1);
            }
        }
        states.SetEquals(["1,1,1", expected]).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Referential action uses the live image after a discovered child commits or rolls back")]
    [InlineData("DELETE FROM p", null, false)]
    [InlineData("UPDATE p SET k=2", 2, false)]
    [InlineData("DELETE FROM p", null, true)]
    [InlineData("UPDATE p SET k=2", 2, true)]
    public async Task CascadeAsync_InFlightChild_ShouldKeepTheLiveImage(string sql, int? parent, bool commit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("child", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await using var other = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE p(k INT PRIMARY KEY)");
        await Execute(s, "CREATE TABLE c(id INT PRIMARY KEY CLUSTERED,p INT REFERENCES p(k) ON DELETE SET NULL ON UPDATE CASCADE,n INT)");
        await Execute(s, "INSERT INTO p VALUES(1)");
        await Execute(s, "INSERT INTO c VALUES(10,1,42)");
        await using var tx = await other.BeginTransactionAsync();
        var mark = db.Coordinator.LockManager.MarkStatement(tx.Context.Sequence);
        await Execute(other, "UPDATE c SET n=999");
        // Model the discovery window in which a writer holds the replacement
        // parent and a cascade owns its predecessor. Release only this test
        // writer's grants and stop the cascade before it can lock the child.
        db.Coordinator.LockManager.ReleaseSince(mark);
        using var release = new ManualResetEventSlim();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SqlPlanExecutor.RowDecoded = values =>
        {
            if (values.Length == 3 && Equals(values[2], 999) && read.TrySetResult()) { release.Wait(timeout.Token); }
        };
        try
        {
            await using var writer = await s.BeginTransactionAsync(IsolationLevel.ReadCommitted, timeout.Token);
            var changing = Task.Run(() => Execute(s, sql), timeout.Token);
            await Task.WhenAny(read.Task, changing).WaitAsync(timeout.Token);
            read.Task.IsCompleted.ShouldBeTrue();
            if (commit) { await tx.CommitAsync(timeout.Token); }
            else { await tx.RollbackAsync(timeout.Token); }
            release.Set();
            await changing;
            s.LastRepeats.ShouldBe(0);
            await writer.CommitAsync(timeout.Token);
            (await Rows(s, "SELECT * FROM c")).Single().ShouldBe([10, parent, commit ? 999 : 42]);
        }
        finally
        {
            release.Set();
            SqlPlanExecutor.RowDecoded = null;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Both scan and index detect a held child whose number still exists")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteAsync_SnapshotOnlyChild_ShouldFail(bool indexed)
    {
        await using var engine = SqlDatabaseEngine.Create("both", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await using var writer = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE p(k INT PRIMARY KEY CLUSTERED)");
        await Execute(s, "CREATE TABLE c(id INT PRIMARY KEY CLUSTERED,p INT REFERENCES p(k) ON DELETE CASCADE)");
        if (indexed) { await Execute(s, "CREATE INDEX parent_key ON c(p)"); }
        await Execute(s, "INSERT INTO p VALUES(1),(2)");
        await Execute(s, "INSERT INTO c VALUES(10,1)");
        await using var snapshot = await s.BeginTransactionAsync(IsolationLevel.Snapshot);
        await Execute(writer, "UPDATE c SET p=2");
        await Refuses(s, "DELETE FROM p WHERE k=1", "CS04005");
        (await Rows(s, "SELECT * FROM c")).Single().ShouldBe([10, 1]);
        await snapshot.RollbackAsync();
        await Execute(s, "DELETE FROM p WHERE k=1");
        (await Rows(s, "SELECT * FROM c")).Single().ShouldBe([10, 2]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A conflict names the other transaction only where it left a version")]
    [InlineData("UPDATE t SET n=9", "UPDATE t SET n=5", "modified by concurrently committed transaction")]
    [InlineData("UPDATE t SET k=9", "UPDATE t SET n=5", "deleted the row or gave it another clustering key")]
    [InlineData("DELETE FROM t", "UPDATE t SET n=5", "deleted the row or gave it another clustering key")]
    [InlineData("DELETE FROM t", "DELETE FROM t USING s WHERE t.k=s.k", "deleted the row or gave it another clustering key")]
    [InlineData("DELETE FROM t", "MERGE INTO t USING s ON t.k=s.k WHEN MATCHED THEN DELETE", "deleted the row or gave it another clustering key")]
    [InlineData("DELETE FROM t", "INSERT INTO c VALUES(1,1)", "deleted the referenced row or changed its key")]
    [InlineData("DELETE FROM t", "SELECT * FROM t FOR UPDATE", "changed after source association collection")]
    public async Task ExecuteAsync_LostRow_ShouldSayWhatHappened(string first, string second, string text)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lost", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await using var other = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,n INT)");
        await Execute(session, "CREATE TABLE c(id INT PRIMARY KEY,k INT REFERENCES t(k))");
        await Execute(session, "CREATE TABLE s(k INT PRIMARY KEY)");
        await Execute(session, "INSERT INTO t VALUES(1,1)");
        await Execute(session, "INSERT INTO s VALUES(1)");
        await using var held = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
        await using var change = await other.BeginTransactionAsync();
        await Execute(other, first);
        await change.CommitAsync();
        if (first == "UPDATE t SET n=9") { text += $" {change.Context.Sequence} "; }

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(() => Execute(session, second));

        // Assert
        error.Message.ShouldContain(text);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A DELETE reports a row that another transaction replaced before a foreign key")]
    [InlineData("NONCLUSTERED", "NO ACTION", "UPDATE p SET n=9 WHERE k=1", "DELETE FROM p WHERE k=1")]
    [InlineData("CLUSTERED", "NO ACTION", "UPDATE p SET n=9 WHERE k=1", "DELETE FROM p WHERE k=1")]
    [InlineData("NONCLUSTERED", "RESTRICT", "UPDATE p SET n=9 WHERE k=1", "DELETE FROM p WHERE k=1")]
    [InlineData("CLUSTERED", "RESTRICT", "UPDATE p SET n=9 WHERE k=1", "DELETE FROM p WHERE k=1")]
    [InlineData("NONCLUSTERED", "NO ACTION", "UPDATE p SET n=9 WHERE k=2", "DELETE FROM p")]
    [InlineData("CLUSTERED", "NO ACTION", "UPDATE p SET n=9 WHERE k=2", "DELETE FROM p")]
    [InlineData("NONCLUSTERED", "NO ACTION", "UPDATE t SET n=9 WHERE k=2", "DELETE FROM t")]
    [InlineData("CLUSTERED", "NO ACTION", "UPDATE t SET n=9 WHERE k=2", "DELETE FROM t")]
    public async Task DeleteAsync_ReplacedRow_ShouldConflictBeforeTheForeignKey(string storage, string action, string change, string delete)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("replaced", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await using var other = await db.CreateSessionAsync();
        await Execute(session, $"CREATE TABLE p(k INT PRIMARY KEY {storage},n INT)");
        await Execute(session, "CREATE TABLE cleared(id INT PRIMARY KEY,p INT REFERENCES p(k) ON DELETE SET NULL)");
        await Execute(session, $"CREATE TABLE kept(id INT PRIMARY KEY,p INT REFERENCES p(k) ON DELETE {action})");
        await Execute(session, $"CREATE TABLE t(k INT PRIMARY KEY {storage},up INT REFERENCES t(k) ON DELETE {action},n INT)");
        await Execute(session, "INSERT INTO p VALUES(1,1),(2,2)");
        await Execute(session, "INSERT INTO kept VALUES(1,1)");
        await Execute(session, "INSERT INTO t VALUES(1,NULL,1),(2,1,1)");
        await using var held = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
        await Execute(other, change);

        // Act
        await Refuses(session, delete, "CS04005");

        // Assert
        await held.RollbackAsync();
        if (delete.EndsWith('t')) { await Execute(session, delete); }
        else { await Refuses(session, delete, "CS03039"); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An UPDATE reports a row that another transaction replaced before a foreign key, but after a CHECK")]
    [InlineData("NO ACTION", "UPDATE p SET n=9 WHERE k=1", "UPDATE p SET k=7 WHERE k=1", "CS04005", "CS03039")]
    [InlineData("RESTRICT", "UPDATE p SET n=9 WHERE k=1", "UPDATE p SET k=7 WHERE k=1", "CS04005", "CS03039")]
    [InlineData("NO ACTION", "UPDATE p SET n=9 WHERE k=2", "UPDATE p SET k=k+7", "CS04005", "CS03039")]
    [InlineData("NO ACTION", "UPDATE p SET n=9 WHERE k=1", "UPDATE p SET k=7 FROM (SELECT 1 AS a) s WHERE p.k=s.a", "CS04005", "CS03039")]
    [InlineData("NO ACTION", "UPDATE kept SET n=9 WHERE id=1", "UPDATE kept SET p=p+7 WHERE id=1", "CS04005", "CS03039")]
    [InlineData("NO ACTION", "UPDATE kept SET n=9 WHERE id=2", "UPDATE kept SET p=p+7", "CS04005", "CS03039")]
    [InlineData("NO ACTION", "UPDATE kept SET n=9 WHERE id=1", "UPDATE kept SET p=7 FROM (SELECT 1 AS a) s WHERE kept.id=s.a", "CS04005", "CS03039")]
    [InlineData("NO ACTION", "UPDATE t SET n=9 WHERE k=2", "UPDATE t SET k=k+7", "CS04005", "CS03039")]
    [InlineData("NO ACTION", "UPDATE p SET n=9 WHERE k=1", "UPDATE p SET n=n+900 WHERE k=1", "CS03038", "CS03038")]
    [InlineData("NO ACTION", "UPDATE p SET n=9 WHERE k=1", "UPDATE p SET n=900 FROM (SELECT 1 AS a) s WHERE p.k=s.a", "CS03038", "CS03038")]
    public async Task UpdateAsync_ReplacedRow_ShouldConflictBeforeTheForeignKey(string action, string change, string update, string old, string current)
    {
        await using var engine = SqlDatabaseEngine.Create("replaced", new());
        foreach (string storage in new[] { "NONCLUSTERED", "CLUSTERED" })
        {
            // Arrange
            var db = await engine.CreateDatabaseAsync(storage);
            await using var session = await db.CreateSessionAsync();
            await using var other = await db.CreateSessionAsync();
            await Execute(session, $"CREATE TABLE p(k INT PRIMARY KEY {storage},n INT CHECK(n<100))");
            await Execute(session, $"CREATE TABLE kept(id INT PRIMARY KEY {storage},p INT REFERENCES p(k) ON UPDATE {action},n INT)");
            await Execute(session, $"CREATE TABLE t(k INT PRIMARY KEY {storage},up INT REFERENCES t(k) ON UPDATE {action},n INT)");
            await Execute(session, "INSERT INTO p VALUES(1,1),(2,1)");
            await Execute(session, "INSERT INTO kept VALUES(1,1,1),(2,1,1)");
            await Execute(session, "INSERT INTO t VALUES(1,NULL,1),(2,1,1)");
            await using var held = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
            await Execute(other, change);

            // Act
            await Refuses(session, update, old);

            // Assert
            await held.RollbackAsync();
            await Refuses(session, update, current);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A replaced row that a third transaction holds ends in a conflict, at once or after the wait for the row")]
    [InlineData("UPDATE t SET n=9 WHERE k=1", "CS04005", "CS04005")]
    [InlineData("DELETE FROM t WHERE k=1", "CS04005", "CS04005")]
    [InlineData("SELECT n FROM t WHERE k=1 FOR UPDATE", "CS04064", "CS04064")]
    [InlineData("MERGE INTO t USING (SELECT 1 AS a) s ON t.k=s.a WHEN MATCHED THEN UPDATE SET n=9", "CS04064", "CS04064")]
    [InlineData("SELECT n FROM t WHERE k=1 FOR UPDATE NOWAIT", "CS04064", "CS04077")]
    [InlineData("SELECT n FROM t WHERE k=1 FOR UPDATE SKIP LOCKED", "CS04064", "0 rows")]
    public async Task ExecuteAsync_ReplacedRowHeldByAnother_ShouldConflict(string sql, string records, string leaves)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using var engine = SqlDatabaseEngine.Create("held", new());
        foreach (string storage in new[] { "NONCLUSTERED", "CLUSTERED" })
        {
            // Arrange
            var db = await engine.CreateDatabaseAsync(storage);
            await using var session = await db.CreateSessionAsync();
            await using var writer = await db.CreateSessionAsync();
            await using var holder = await db.CreateSessionAsync();
            await Execute(writer, $"CREATE TABLE t(k INT PRIMARY KEY {storage},n INT)");
            await Execute(writer, "INSERT INTO t VALUES(1,1)");
            await using var old = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
            (await Rows(session, "SELECT n FROM t")).Single()[0].ShouldBe(1);
            await Execute(writer, "UPDATE t SET n=2");
            await using var held = await holder.BeginTransactionAsync();
            await Execute(holder, "SELECT n FROM t FOR SHARE");
            int queued = 0;
            using var waits = new LockWaitListener(db.Name);
            waits.Observed = written => { if (written.EventName == "LockWaitStart") { Interlocked.Increment(ref queued); } };

            // Act
            // The lock of a clustered row covers all its versions, so only that form finds it busy.
            bool waiting = storage == "CLUSTERED" && leaves == records;
            var pending = OutcomeAsync(session, sql, timeout.Token);
            if (waiting)
            {
                await waits.WaitForWaitAsync(old.Context.Sequence, timeout.Token);
                pending.IsCompleted.ShouldBeFalse();
                await held.RollbackAsync();
            }
            string outcome = await pending;

            // Assert
            outcome.ShouldBe(storage == "CLUSTERED" ? leaves : records);
            queued.ShouldBe(waiting ? 1 : 0);
            (await Rows(writer, "SELECT n FROM t")).Single()[0].ShouldBe(2);
        }

        static async Task<string> OutcomeAsync(SqlDatabaseSession session, string sql, CancellationToken token)
        {
            try
            {
                await using var result = (await session.ExecuteAsync(sql, cancellationToken: token)).ShouldBeAssignableTo<DatabaseResultSet>()!;
                int rows = 0;
                await foreach (var row in result.GetRowsAsync(token)) { rows++; }
                return rows.ToString(System.Globalization.CultureInfo.InvariantCulture) + " rows";
            }
            catch (DatabaseException error) { return error.Diagnostics.First().Code!; }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A referential action counts each clustered child once")]
    [InlineData("DELETE FROM p")]
    [InlineData("UPDATE p SET k=2")]
    public async Task CascadeAsync_ManyChildren_ShouldCountEachRowOnce(string sql)
    {
        // Arrange
        await using var pair = await SqlTablePair.CreateAsync();
        await pair.RunAsync("CREATE TABLE p(k INT PRIMARY KEY {storage})");
        await pair.RunAsync("CREATE TABLE c(k INT PRIMARY KEY {storage},p INT REFERENCES p(k) ON DELETE CASCADE ON UPDATE CASCADE,v VARCHAR(400))");
        await pair.RunAsync("INSERT INTO p VALUES(1)");
        await pair.RunAsync("INSERT INTO c SELECT i,1,RPAD('x',400,'y') FROM generate_series(1,500) g(i)");

        // Act
        await pair.ChangeAsync(sql);

        // Assert
        var (records, leaves) = pair.ReadPeakMemory();
        ((double)leaves).ShouldBeInRange(records * 0.9, records * 1.1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Partial uniqueness handles distinct nulls, late inserts and predicate transitions")]
    public async Task UpdateAsync_PartialAndRepeatedUpsert_ShouldRetainMembership()
    {
        await using var pair = await SqlTablePair.CreateAsync(65536);
        await pair.RunAsync("CREATE TABLE t(k INT PRIMARY KEY {storage},b INT,v INT)");
        await pair.RunAsync("CREATE UNIQUE INDEX part ON t(b) INCLUDE(v) WHERE v>0");
        await pair.RunAsync("INSERT INTO t SELECT i,CASE WHEN i%4=0 THEN NULL ELSE i END,1 FROM generate_series(1,60) g(i)");
        await pair.ChangeAsync("UPDATE t SET v=CASE WHEN k%3=0 THEN 0 ELSE 2 END");
        await pair.ChangeAsync("UPDATE t SET b=b+1,v=3");
        await pair.ChangeAsync("UPDATE t SET b=NULL WHERE k=2");
        await pair.CompareAsync("SELECT k,b,v FROM t WHERE v>0 ORDER BY b,k");
        await pair.RunAsync("INSERT INTO t SELECT i%60+1,NULL,4 FROM generate_series(1,200) g(i) ON CONFLICT(k) DO UPDATE SET v=5", "CS05036");
        await pair.CompareAsync("SELECT * FROM t ORDER BY k");
    }

    private static readonly string[] _changes =
    [
        "UPDATE t SET n=5", "UPDATE t SET b=3", "UPDATE t SET k=7",
        "UPDATE t SET k=7;UPDATE t SET k=1", "DELETE FROM t", "DELETE FROM t;INSERT INTO t VALUES(1,2,3,9)",
    ];

    [Fact(DisplayName = "Cohesion Test [Sql] - Two writers agree on waits, retries, results, serialization failures and final rows")]
    public async Task ExecuteAsync_WaitMatrix_ShouldMatchRecordVersions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var pair = await SqlTablePair.CreateAsync();
        await pair.RunAsync("CREATE TABLE t(k INT PRIMARY KEY {storage},a INT UNIQUE,b INT,n INT)");
        await pair.RunAsync("CREATE INDEX by_b ON t(b) INCLUDE(a)");
        await pair.RunAsync("CREATE TABLE c(id INT PRIMARY KEY {storage},a INT REFERENCES t(a))");
        await pair.RunAsync("CREATE TABLE s(a INT PRIMARY KEY,n INT)");
        await pair.RunAsync("INSERT INTO s VALUES(2,7)");
        string[] commands =
        [
            "UPDATE t SET n=n+1 WHERE a=2 RETURNING k,n",
            "DELETE FROM t WHERE a=2 RETURNING k",
            "UPDATE t SET n=t.n+s.n FROM s WHERE t.a=s.a RETURNING t.k,t.n",
            "DELETE FROM t USING s WHERE t.a=s.a RETURNING t.k",
            "MERGE INTO t USING s ON t.a=s.a WHEN MATCHED THEN UPDATE SET n=t.n+1 RETURNING t.n",
            "MERGE INTO t USING s ON t.a=s.a WHEN MATCHED THEN DELETE RETURNING t.k",
            "MERGE INTO t USING s ON t.a=s.a WHEN MATCHED THEN DO NOTHING WHEN NOT MATCHED THEN INSERT VALUES(1,2,3,4)",
            "MERGE INTO t USING s ON t.a=s.a+1 WHEN NOT MATCHED BY SOURCE THEN UPDATE SET n=t.n+1",
            "INSERT INTO t VALUES(1,2,3,4) ON CONFLICT(a) DO UPDATE SET n=t.n+1 RETURNING k,n",
            "INSERT INTO t VALUES(1,2,3,4) ON CONFLICT(a) DO NOTHING",
            "SELECT * FROM t WHERE a=2 FOR UPDATE", "SELECT * FROM t FOR SHARE",
            "SELECT * FROM t FOR UPDATE SKIP LOCKED", "SELECT * FROM t FOR UPDATE NOWAIT",
            "INSERT INTO c VALUES(1,2)",
        ];
        foreach (string second in commands)
        {
            foreach (var level in new IsolationLevel?[] { null, IsolationLevel.ReadCommitted, IsolationLevel.Snapshot })
            {
                foreach (bool commit in new[] { false, true })
                {
                    for (int i = 0; i < _changes.Length; i++)
                    {
                        await pair.RunAsync("INSERT INTO t VALUES(1,2,1,0)");
                        bool merge = second.StartsWith("MERGE", StringComparison.Ordinal) && !second.Contains("DO NOTHING", StringComparison.Ordinal);
                        bool child = second.StartsWith("INSERT INTO c", StringComparison.Ordinal);
                        bool newTarget = merge && commit && i == 5 && level == IsolationLevel.ReadCommitted;
                        await pair.RaceAsync(_changes[i], second, commit, level, timeout.Token,
                            child && i < 4, merge && i is 2 or 4 or 5, newTarget);
                        if (!newTarget)
                        {
                            await pair.CompareAsync("SELECT * FROM t ORDER BY k");
                            await pair.CompareAsync("SELECT k,n FROM t WHERE a=2");
                            await pair.CompareAsync("SELECT k,b,n FROM t WHERE b>=0 ORDER BY b");
                        }
                        if (child)
                        {
                            if (!(level == IsolationLevel.Snapshot && commit && i < 4)) { await pair.CompareAsync("SELECT * FROM c"); }
                            await pair.RunAsync("DELETE FROM c");
                        }
                        await pair.RunAsync("DELETE FROM t");
                    }
                }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Each referential action observes a locked child's live values")]
    [InlineData("CASCADE")]
    [InlineData("SET NULL")]
    [InlineData("SET DEFAULT")]
    [InlineData("NO ACTION")]
    [InlineData("RESTRICT")]
    public async Task ExecuteAsync_ActionWaits_ShouldMatchRecords(string action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var pair = await SqlTablePair.CreateAsync();
        await pair.RunAsync("CREATE TABLE p(id INT PRIMARY KEY {storage})");
        await pair.RunAsync($"CREATE TABLE t(k INT PRIMARY KEY {{storage}},a INT DEFAULT 8 REFERENCES p(id) ON UPDATE {action} ON DELETE {action},b INT,n INT)");
        await pair.RunAsync("CREATE INDEX by_b ON t(b) INCLUDE(a)");
        foreach (string second in new[] { "UPDATE p SET id=4 WHERE id=2", "DELETE FROM p WHERE id=2" })
        {
            foreach (var level in new IsolationLevel?[] { null, IsolationLevel.ReadCommitted, IsolationLevel.Snapshot })
            {
                foreach (bool commit in new[] { false, true })
                {
                    foreach (string first in _changes)
                    {
                        await pair.RunAsync("INSERT INTO p VALUES(2),(8)");
                        await pair.RunAsync("INSERT INTO t VALUES(1,2,1,0)");
                        await pair.RaceAsync(first, second, commit, level, timeout.Token);
                        await pair.CompareAsync("SELECT * FROM t ORDER BY k");
                        await pair.CompareAsync("SELECT k,b,n FROM t WHERE b>0 ORDER BY b");
                        await pair.CompareAsync("SELECT * FROM p ORDER BY id");
                        await pair.RunAsync("DELETE FROM t");
                        await pair.RunAsync("DELETE FROM p");
                    }
                }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Random joined writes, upserts and rollbacks preserve every access path")]
    [InlineData(251, 65536, false)]
    [InlineData(601, 16777216, false)]
    [InlineData(251, 65536, true)]
    [InlineData(601, 16777216, true)]
    public async Task ChangeAsync_SeededStatements_ShouldMatchAllIndexes(int seed, int budget, bool rewrite)
    {
        var random = new Random(seed);
        await using var pair = await SqlTablePair.CreateAsync(budget);
        await pair.RunAsync(rewrite
            ? "CREATE TABLE t(k INT CONSTRAINT pk PRIMARY KEY {storage},a INT UNIQUE,b INT,n INT)"
            : "CREATE TABLE t(k INT PRIMARY KEY {storage},a INT UNIQUE,b INT,n INT)");
        await pair.RunAsync("CREATE INDEX by_b ON t(b) INCLUDE(n) WHERE b>0");
        await pair.RunAsync("CREATE TABLE s(a INT PRIMARY KEY,n INT)");
        await pair.RunAsync("INSERT INTO s VALUES(2,7),(3,5)");
        await pair.RunAsync("INSERT INTO t SELECT i,i,i%3,i FROM generate_series(1,12) g(i)");
        await pair.RunAsync("BEGIN ISOLATION LEVEL REPEATABLE READ", reader: true);
        for (int round = 0; round < 8; round++)
        {
            if (rewrite)
            {
                switch (round)
                {
                    case 0: await pair.RunAsync("ALTER TABLE t ALTER COLUMN k TYPE INT USING k+0"); break;
                    case 1: await pair.RunAsync("ALTER TABLE t ALTER COLUMN n TYPE INT USING n+0"); break;
                    case 2:
                        await pair.RunAsync("CREATE UNIQUE NONCLUSTERED INDEX pk ON t(k) WITH (DROP_EXISTING = ON)");
                        break;
                    case 3: await pair.RunAsync("CREATE {storage} INDEX by_bk ON t(b,k)"); break;
                    case 4: await pair.RunAsync("DROP INDEX by_bk ON t"); break;
                    case 5:
                        await pair.RunAsync("CREATE UNIQUE {storage} INDEX pk ON t(k) WITH (DROP_EXISTING = ON)");
                        break;
                    case 6: await pair.RewriteAsync("t"); break;
                    case 7:
                        await pair.RunAsync("ALTER TABLE t DROP CONSTRAINT pk");
                        await pair.RunAsync("ALTER TABLE t ADD CONSTRAINT pk PRIMARY KEY {storage}(k)");
                        break;
                }
            }
            await pair.RunAsync("BEGIN");
            await pair.RunAsync("SAVEPOINT mark");
            for (int i = 0; i < 10; i++)
            {
                int id = random.Next(1, 12);
                string sql = random.Next(7) switch
                {
                    0 => $"UPDATE t SET n=n+1,b=(b+1)%3 WHERE a>={id}",
                    1 => $"DELETE FROM t WHERE a={id}",
                    2 => "DELETE FROM t USING s WHERE s.a=t.a",
                    3 => "UPDATE t SET n=t.n+s.n FROM s WHERE t.a=s.a",
                    4 => "MERGE INTO t USING s ON t.a=s.a WHEN MATCHED THEN UPDATE SET n=s.n WHEN NOT MATCHED THEN INSERT VALUES(s.a,s.a,2,s.n)",
                    5 => $"INSERT INTO t VALUES({id},{id},2,9) ON CONFLICT(a) DO UPDATE SET n=t.n+1",
                    _ => $"INSERT INTO t VALUES({id},{id},2,9) ON CONFLICT(k) DO NOTHING",
                };
                await pair.ChangeAsync(sql);
                if (i == 5 && random.Next(2) == 0) { await pair.RunAsync("ROLLBACK TO SAVEPOINT mark"); }
                foreach (string query in new[] { "SELECT * FROM t ORDER BY k", "SELECT k,a FROM t WHERE a>0 ORDER BY a",
                    "SELECT k,b,n FROM t WHERE b>0 ORDER BY b,k" })
                {
                    await pair.CompareAsync(query);
                    await pair.CompareAsync(query, reader: true);
                }
            }
            await pair.RunAsync(round % 3 == 0 ? "ROLLBACK" : "COMMIT");
        }
        await pair.RunAsync("ROLLBACK", reader: true);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Seeded parent changes combine deferred actions and savepoints")]
    [InlineData("CASCADE", 521)]
    [InlineData("SET NULL", 433)]
    [InlineData("SET DEFAULT", 613)]
    [InlineData("RESTRICT", 271)]
    [InlineData("NO ACTION", 937)]
    public async Task ChangeAsync_SeededReferences_ShouldKeepSnapshots(string action, int seed)
    {
        var random = new Random(seed);
        await using var pair = await SqlTablePair.CreateAsync(131072);
        await pair.RunAsync("CREATE TABLE p(k INT PRIMARY KEY {storage})");
        await pair.RunAsync("CREATE TABLE t(k INT PRIMARY KEY {storage},n INT,a INT DEFAULT 0 REFERENCES p(k) " +
            $"ON UPDATE {action} ON DELETE {action} DEFERRABLE INITIALLY DEFERRED)");
        await pair.RunAsync("CREATE INDEX by_a ON t(a) INCLUDE(n)");
        await pair.RunAsync("INSERT INTO p SELECT i FROM generate_series(0,8) g(i)");
        await pair.RunAsync("INSERT INTO t SELECT i,i,(i%8)+1 FROM generate_series(1,40) g(i)");
        await pair.RunAsync("BEGIN ISOLATION LEVEL REPEATABLE READ", reader: true);
        for (int round = 0; round < 10; round++)
        {
            int id = random.Next(1, 9);
            await pair.RunAsync("BEGIN");
            await pair.ChangeAsync($"UPDATE t SET n=n+{round} WHERE a={id}");
            await pair.RunAsync("SAVEPOINT mark");
            string change = random.Next(2) == 0 ? $"DELETE FROM p WHERE k={id}" : $"UPDATE p SET k=k+10 WHERE k={id}";
            await pair.RunAsync(change, action == "RESTRICT" ? "CS03039" : null);
            if (action != "RESTRICT")
            {
                await pair.CompareAsync("SELECT * FROM t ORDER BY k");
                await pair.CompareAsync("SELECT k,a,n FROM t WHERE a>=0 ORDER BY a,k");
                await pair.RunAsync("SET CONSTRAINTS ALL IMMEDIATE", action == "NO ACTION" ? "CS03039" : null);
            }
            await pair.RunAsync("ROLLBACK TO SAVEPOINT mark");
            await pair.RunAsync(random.Next(3) == 0 ? "ROLLBACK" : "COMMIT");
            foreach (var query in new[] { "SELECT * FROM t ORDER BY k", "SELECT k,a,n FROM t WHERE a>=0 ORDER BY a,k",
                "SELECT k FROM p ORDER BY k" })
            {
                await pair.CompareAsync(query);
                await pair.CompareAsync(query, reader: true);
            }
        }
        await pair.RunAsync("ROLLBACK", reader: true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Clustered places retain maximum keys in memory and across temporary blocks")]
    public async Task ReadBatchAsync_WideKeys_ShouldSpillAndLockInParts()
    {
        var folder = Directory.CreateTempSubdirectory("clustered-places-");
        try
        {
            await using var engine = SqlDatabaseEngine.Create("places", new()
            { TempDirectory = folder.FullName, StatementMemoryBudget = 32768 });
            var db = await engine.CreateDatabaseAsync("db");
            await using var session = await db.CreateSessionAsync();
            var metrics = new SqlStatementMetrics();
            using (var places = new SqlRowPlaces(metrics, 32768, session, clustered: true))
            {
                for (int i = 1; i <= 90; i++)
                {
                    byte[] key = Enumerable.Repeat((byte)i, BTreeIndex.MaxKeyLength).ToArray();
                    places.Add(new SqlRowId((ulong)(91 - i)), CancellationToken.None, key);
                }
                places.Complete(CancellationToken.None);
                places.IsSpilled.ShouldBeTrue();
                using var reader = places.Read();
                for (int i = 1; i <= 90; i++)
                {
                    reader.TryReadClustered(out var row, out var key, CancellationToken.None).ShouldBeTrue();
                    row.Number.ShouldBe((ulong)(91 - i));
                    key.ShouldBe(Enumerable.Repeat((byte)i, 1024).ToArray());
                }
            }
            SqlHashSpillMetrics.DetachJoinTemp(metrics)?.Dispose();
            metrics.HashMemoryBytes.ShouldBe(0);
            await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,n INT UNIQUE)");
            await Execute(session, "INSERT INTO t SELECT i,i FROM generate_series(1,20000) g(i)");
            await Execute(session, "UPDATE t SET k=k+1,n=n+1");
            (await Rows(session, "SELECT COUNT(*) FROM t WHERE k=n")).Single()[0].ShouldBe(20000L);
            (await Rows(session, "SELECT k FROM t WHERE n=20001")).Single()[0].ShouldBe(20001);
            await Execute(session, "DELETE FROM t");
            (await Rows(session, "SELECT * FROM t")).ShouldBeEmpty();
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Mixed referential upsert, MERGE and locking joins use the current row through unchanged indexes")]
    public async Task ExecuteAsync_MixedActions_ShouldKeepPlannedNamesSeparate()
    {
        await using var pair = await SqlTablePair.CreateAsync();
        await pair.RunAsync("CREATE TABLE p(k INT PRIMARY KEY {storage},u INT UNIQUE,n INT)");
        await pair.RunAsync("CREATE TABLE c(id INT PRIMARY KEY {storage},p INT REFERENCES p(k) ON UPDATE CASCADE ON DELETE CASCADE)");
        await pair.RunAsync("CREATE TABLE s(u INT PRIMARY KEY,n INT)");
        await pair.RunAsync("INSERT INTO s VALUES(1,3),(2,4),(3,5)");
        await pair.RunAsync("INSERT INTO p VALUES(1,1,1)");
        await pair.RunAsync("INSERT INTO c VALUES(1,1)");
        await pair.RunAsync("BEGIN");
        await pair.ChangeAsync("UPDATE p SET n=2");
        await pair.CompareAsync("SELECT p.n FROM s JOIN p ON p.u=s.u WHERE s.u=1 FOR UPDATE OF p");
        await pair.CompareAsync("INSERT INTO p VALUES(5,1,3),(6,2,4) ON CONFLICT(u) DO UPDATE SET k=5 RETURNING k,n");
        await pair.CompareAsync("SELECT * FROM c");
        await pair.ChangeAsync("MERGE INTO p USING s ON p.u=s.u WHEN MATCHED AND p.u=1 THEN UPDATE SET k=7 " +
            "WHEN MATCHED THEN DELETE WHEN NOT MATCHED THEN INSERT VALUES(8,s.u,s.n)");
        await pair.CompareAsync("SELECT * FROM p ORDER BY u");
        await pair.CompareAsync("SELECT * FROM c");
        await pair.RunAsync("COMMIT");
        await pair.CompareAsync("SELECT * FROM p WHERE u>0 ORDER BY u", reader: true);
        await pair.CheckLiveNumbersAsync("p", 2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A clustered self reference grants only the parent predating the batches")]
    public async Task InsertAsync_OwnParents_ShouldSkipEarlierNumbers()
    {
        await using var engine = SqlDatabaseEngine.Create("parents", new() { StatementMemoryBudget = 65536 });
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE t(i INT PRIMARY KEY CLUSTERED,p INT REFERENCES t(i))");
        await Execute(s, "INSERT INTO t VALUES(0,NULL)");
        var table = db.Catalog.Tables.Single();
        db.IndexManager.TryGetIndex(table.ObjectId, table.ClusteredIndex!.Name, out var main).ShouldBeTrue();
        await using var tx = await s.BeginTransactionAsync();
        await Execute(s, "INSERT INTO t SELECT i,CASE WHEN i>4 THEN i-4 ELSE 0 END FROM generate_series(1,8) s(i)");
        var probe = await db.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        var grants = new List<bool>();
        try
        {
            await using var cursor = main.OpenVersionCursor(IndexKeyRange.All);
            while (await cursor.MoveNextAsync())
            {
                var row = LockResource.Entry(table.ObjectId, cursor.CurrentEntryReference);
                grants.Add(!db.Coordinator.LockManager.TryAcquire(probe.Sequence, row, LockMode.Exclusive));
            }
        }
        finally { await db.Coordinator.RollbackAsync(probe, CancellationToken.None); }
        grants.ShouldBe([true, false, false, false, false, false, false, false, false]);
        await tx.CommitAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Widely spaced upsert numbers and a dense block share a bounded set")]
    public void AddWrittenRow_SparseAndDense_ShouldTrackOnlyWrittenNumbers()
    {
        var batch = new SqlInsertBatch(new SqlInsertSelectPlan(null!, [], null!), false, new SqlStatementMetrics(), 65536);
        for (ulong block = 1; block <= 300; block++)
        { batch.AddWrittenRow(new SqlRowId((block << 16) + 65535), sparse: true); }
        for (ulong bit = 5000; bit > 0; bit--) { batch.AddWrittenRow(new SqlRowId(bit), sparse: true); }
        for (ulong bit = 1; bit <= 5000; bit++) { batch.HasWrittenRow(new SqlRowId(bit)).ShouldBeTrue(); }
        for (ulong block = 1; block <= 300; block++)
        {
            batch.HasWrittenRow(new SqlRowId((block << 16) + 65535)).ShouldBeTrue();
            batch.HasWrittenRow(new SqlRowId((block << 16) + 65534)).ShouldBeFalse();
        }
    }
}
