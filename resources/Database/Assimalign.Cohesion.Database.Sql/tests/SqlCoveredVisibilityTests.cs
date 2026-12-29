using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlCoveredVisibilityTests
{
    private const string Query = "SELECT k,v FROM t WHERE k>=0 ORDER BY k";
    private readonly ITestOutputHelper _output;

    public SqlCoveredVisibilityTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An in-flight writer's new version is invisible and its deleted version remains visible")]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task ExecuteAsync_InFlightWriter_ShouldKeepOldVersion(IsolationLevel isolation)
    {
        await using var engine = SqlDatabaseEngine.Create("covered-inflight", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await SeedAsync(writer);
        await using var transaction = await writer.BeginTransactionAsync();
        await writer.ExecuteAsync("UPDATE t SET v=99 WHERE k=1");
        await writer.ExecuteAsync("DELETE FROM t WHERE k=2");
        await writer.ExecuteAsync("INSERT INTO t VALUES(3,30)");
        await using var snapshot = await reader.BeginTransactionAsync(isolation);

        (await CompareAsync(reader)).ShouldBe([10, 20]);
        (await CompareAsync(writer)).ShouldBe([99, 30]);
        await transaction.CommitAsync();
        (await CompareAsync(reader)).ShouldBe(isolation == IsolationLevel.Snapshot ? new[] { 10, 20 } : [99, 30]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A covered cursor retains one snapshot through writes and purge between leaf batches")]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task ExecuteAsync_WriterBetweenBatches_ShouldPreserveStatementSnapshot(IsolationLevel isolation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = guard.Token;
        await using var engine = SqlDatabaseEngine.Create("covered-batches", new());
        var db = await engine.CreateDatabaseAsync("db", token);
        await using var reader = await db.CreateSessionAsync(token);
        await using var writer = await db.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE TABLE t(k INT,v INT)", cancellationToken: token);
        await writer.ExecuteAsync("CREATE INDEX ix ON t(k) INCLUDE(v)", cancellationToken: token);
        await writer.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(0, 192).Select(k => $"({k},{k})")),
            cancellationToken: token);
        await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        await using var snapshot = await reader.BeginTransactionAsync(isolation, token);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        SqlStatementMetrics.AfterMemoryReservation = (metrics, _) =>
        {
            if (ReferenceEquals(metrics, reader.LastStatementMetrics) && metrics.IndexEntriesRead == 1 && first.TrySetResult())
            { resume.Wait(token); }
        };
        var pending = DedicatedTestTask.Run(() => SqlPartialIndexTests.Rows(reader, Query), token);
        try
        {
            (await Task.WhenAny(first.Task, pending).WaitAsync(token)).ShouldBe(first.Task);
            await writer.ExecuteAsync("UPDATE t SET v=900 WHERE k>=70 AND k<90", cancellationToken: token);
            await writer.ExecuteAsync("DELETE FROM t WHERE k>=150", cancellationToken: token);
            await writer.ExecuteAsync("INSERT INTO t VALUES(200,200)", cancellationToken: token);
            await transaction.CommitAsync(token);
            db.Coordinator.RunVersionPurgePass(token);
        }
        finally
        {
            resume.Set();
            try { await pending; }
            finally { SqlStatementMetrics.AfterMemoryReservation = null; }
        }
        (await pending).Select(row => (int)row[1]!).ShouldBe(Enumerable.Range(0, 192));
        reader.LastStatementMetrics!.IndexEntriesRead.ShouldBe(192);
        reader.LastStatementMetrics.BaseRowsFetched.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Deferred rollback keeps an aborted writer invisible before and after physical undo")]
    public async Task ExecuteAsync_DeferredUndo_ShouldHideWriterAndIgnoreDeleter()
    {
        await using var engine = SqlDatabaseEngine.Create("covered-deferred", new()
        {
            MaintenanceInterval = TimeSpan.FromHours(1),
            CheckpointInterval = TimeSpan.FromHours(1),
            DeferredUndoRetryDelay = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await SeedAsync(writer);
        await using var transaction = await writer.BeginTransactionAsync();
        await writer.ExecuteAsync("UPDATE t SET v=999 WHERE k=1");
        await writer.ExecuteAsync("DELETE FROM t WHERE k=2");
        await writer.ExecuteAsync("INSERT INTO t VALUES(3,30)");

        using (var held = PageWriteLockHolder.LockEveryPage(database.DataStorage))
        {
            await transaction.RollbackAsync();
        }
        database.Coordinator.VersionStore.PendingAbortedPurges.Count.ShouldBe(1);
        await using var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        (await CompareAsync(reader)).ShouldBe([10, 20]);
        database.Coordinator.RunVersionPurgePass(CancellationToken.None);
        database.Coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        (await CompareAsync(reader)).ShouldBe([10, 20]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An open result retains the owner's earlier statement across own inserts, updates and deletes")]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task ExecuteAsync_OwnLaterStatements_ShouldPreserveOpenedResult(IsolationLevel isolation)
    {
        await using var engine = SqlDatabaseEngine.Create("covered-open-result", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session);
        await using var transaction = await session.BeginTransactionAsync(isolation);
        await session.ExecuteAsync("INSERT INTO t VALUES(3,30)");
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(Query);
        session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(3);
        session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0);
        await using var cursor = result.GetRowsAsync().GetAsyncEnumerator();
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.Current.GetValue(1).ShouldBe(10);
        await session.ExecuteAsync("UPDATE t SET k=12,v=200 WHERE k=2");
        await session.ExecuteAsync("DELETE FROM t WHERE k=3");
        await session.ExecuteAsync("INSERT INTO t VALUES(4,40)");
        (await CompareAsync(session)).ShouldBe([10, 40, 200]);

        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.Current.GetValue(1).ShouldBe(20);
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.Current.GetValue(1).ShouldBe(30);
        (await cursor.MoveNextAsync()).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Savepoint rollback restores the owner's covered key, payload and deleted versions")]
    public async Task ExecuteAsync_Savepoint_ShouldUndoOnlyLaterVersions()
    {
        await using var engine = SqlDatabaseEngine.Create("covered-savepoint", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session);
        await using var transaction = await session.BeginTransactionAsync();
        await session.ExecuteAsync("UPDATE t SET v=11 WHERE k=1");
        await session.ExecuteAsync("SAVEPOINT s");
        await session.ExecuteAsync("UPDATE t SET k=4,v=44 WHERE k=1");
        await session.ExecuteAsync("DELETE FROM t WHERE k=2");
        await session.ExecuteAsync("INSERT INTO t VALUES(3,33)");
        (await CompareAsync(session)).ShouldBe([33, 44]);

        await session.ExecuteAsync("ROLLBACK TO SAVEPOINT s");
        (await CompareAsync(session)).ShouldBe([11, 20]);
        await transaction.CommitAsync();
        (await CompareAsync(session)).ShouldBe([11, 20]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A published index on a populated table serves snapshots predating its build")]
    public async Task ExecuteAsync_BuiltAfterSnapshot_ShouldReadHistoricalPayload()
    {
        await using var engine = SqlDatabaseEngine.Create("covered-build", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var ddl = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await ddl.ExecuteAsync("CREATE TABLE t(k INT,v INT)");
        await ddl.ExecuteAsync("INSERT INTO t VALUES(1,10),(2,20)");
        await using var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        await ddl.ExecuteAsync("UPDATE t SET v=11 WHERE k=1");
        await ddl.ExecuteAsync("DELETE FROM t WHERE k=2");
        await ddl.ExecuteAsync("INSERT INTO t VALUES(3,30)");
        await ddl.ExecuteAsync("CREATE INDEX ix ON t(k) INCLUDE(v)");

        (await CompareAsync(reader)).ShouldBe([10, 20]);
        (await CompareAsync(ddl)).ShouldBe([11, 30]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A unique index built after a snapshot gives that snapshot every row of a key")]
    public async Task ExecuteAsync_UniqueIndexAfterSnapshot_ShouldReadEveryRowOfAKey()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("covered-unique", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await writer.ExecuteAsync("CREATE TABLE t(k INT,v INT)");
        await writer.ExecuteAsync("INSERT INTO t VALUES(1,10),(1,11),(2,20)");
        await using var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        await writer.ExecuteAsync("DELETE FROM t WHERE v=11");
        await writer.ExecuteAsync("CREATE UNIQUE INDEX ix ON t(k) INCLUDE(v)");

        // Act
        int[] before = await ValuesAsync(reader, "SELECT v FROM t WHERE k=1 ORDER BY v", 2);
        int[] after = await ValuesAsync(writer, "SELECT v FROM t WHERE k=1 ORDER BY v", 1);

        // Assert
        before.ShouldBe([10, 11]);
        after.ShouldBe([10]);
    }

    private static async Task<int[]> ValuesAsync(SqlDatabaseSession session, string sql, int entries)
    {
        var rows = await SqlPartialIndexTests.Rows(session, sql);
        session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(entries, sql);
        session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0, sql);
        return rows.Select(row => (int)row[0]!).ToArray();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - COUNT(*) counts the rows of its snapshot, from the table or from an index")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_CountAll_ShouldCountVisibleVersions(bool indexed)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("covered-count", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await writer.ExecuteAsync("CREATE TABLE t(k INT,v INT)");
        if (indexed) { await writer.ExecuteAsync("CREATE INDEX ix ON t(k)"); }
        await writer.ExecuteAsync("INSERT INTO t VALUES(1,10),(2,20),(3,30)");
        await using var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);

        // Act: three stored versions have ended for the writer and none has for the reader.
        await using var transaction = await writer.BeginTransactionAsync();
        await writer.ExecuteAsync("DELETE FROM t WHERE k=1");
        await writer.ExecuteAsync("UPDATE t SET v=v+1");
        await writer.ExecuteAsync("INSERT INTO t VALUES(4,40),(5,50)");
        long own = await CountAsync(writer), open = await CountAsync(reader);
        await transaction.CommitAsync();
        long later = await CountAsync(writer), pinned = await CountAsync(reader);

        // Assert
        (own, open, later, pinned).ShouldBe((4, 3, 4, 3));

        async Task<long> CountAsync(SqlDatabaseSession session)
        {
            var rows = await SqlPartialIndexTests.Rows(session, "SELECT COUNT(*) FROM t");
            session.LastStatementMetrics!.AccessPath.ShouldBe(indexed ? "seek:ix" : "scan");
            return (long)rows.Single()[0]!;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Heap and index pruning in either order retain every pinned version")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_IndependentPurge_ShouldHonorOldestSnapshot(bool indexFirst)
    {
        await using var engine = SqlDatabaseEngine.Create("covered-prune", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await SeedAsync(writer);
        await using var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        await writer.ExecuteAsync("UPDATE t SET v=99 WHERE k=1");
        await writer.ExecuteAsync("DELETE FROM t WHERE k=2");

        (await PruneAsync(indexFirst)).ShouldBe(0);
        (await CompareAsync(reader)).ShouldBe([10, 20]);
        (await PruneAsync(!indexFirst)).ShouldBe(0);
        (await CompareAsync(reader)).ShouldBe([10, 20]);
        await snapshot.RollbackAsync();

        (await PruneAsync(indexFirst)).ShouldBeGreaterThan(0);
        (await CompareAsync(writer)).ShouldBe([99]);
        (await PruneAsync(!indexFirst)).ShouldBeGreaterThan(0);
        (await CompareAsync(writer)).ShouldBe([99]);

        ValueTask<long> PruneAsync(bool index)
            => index ? database.IndexManager.PruneAsync(database.Coordinator.PruneBound, CancellationToken.None)
                : database.Coordinator.VersionStore.PruneAsync(database.Coordinator.PruneBound, CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A host rollback during covered result materialization refuses that result")]
    public async Task ExecuteAsync_OwnerEndsDuringRead_ShouldRefusePartialResult()
    {
        await using var engine = SqlDatabaseEngine.Create("covered-host-rollback", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session);
        await using var transaction = await session.BeginTransactionAsync();
        await session.ExecuteAsync("UPDATE t SET v=1234 WHERE k=1");
        bool rolledBack = false;
        SqlStatementMetrics.AfterMemoryReservation = (metrics, _) =>
        {
            if (rolledBack || metrics.IndexEntriesRead == 0) { return; }
            rolledBack = true;
            transaction.RollbackAsync().AsTask().GetAwaiter().GetResult();
        };
        try
        {
            await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(Query));
        }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }
        rolledBack.ShouldBeTrue();
        (await CompareAsync(session)).ShouldBe([10, 20]);
    }

    private static async Task SeedAsync(SqlDatabaseSession session)
    {
        await session.ExecuteAsync("CREATE TABLE t(k INT,v INT)");
        await session.ExecuteAsync("CREATE INDEX ix ON t(k) INCLUDE(v)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,10),(2,20)");
    }

    private static async Task<int[]> CompareAsync(SqlDatabaseSession session)
    {
        var covered = await SqlPartialIndexTests.Rows(session, Query);
        session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(covered.Length);
        session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0);
        session.ForceHeapForCoveredReads = true;
        try
        {
            var heap = await SqlPartialIndexTests.Rows(session, Query);
            session.LastStatementMetrics!.BaseRowsFetched.ShouldBeGreaterThanOrEqualTo(heap.Length);
            heap.Length.ShouldBe(covered.Length);
            for (int i = 0; i < covered.Length; i++) { covered[i].ShouldBe(heap[i]); }
        }
        finally { session.ForceHeapForCoveredReads = false; }
        return covered.Select(row => (int)row[1]!).ToArray();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Two thousand seeded writer transactions agree with the heap on the identical snapshot")]
    public async Task ExecuteAsync_ConcurrentWriters_ShouldMatchForcedHeapRowForRow()
    {
        const int seed = 730193;
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = guard.Token;
        await using var engine = SqlDatabaseEngine.Create("covered-oracle", new());
        var db = await engine.CreateDatabaseAsync("db", token);
        await using var reader = await db.CreateSessionAsync(token);
        await using var left = await db.CreateSessionAsync(token);
        await using var right = await db.CreateSessionAsync(token);
        await reader.ExecuteAsync("CREATE TABLE t(k INT,id INT,v INT,pad INT)", cancellationToken: token);
        await reader.ExecuteAsync("CREATE INDEX ix ON t(k,id) INCLUDE(v)", cancellationToken: token);
        await reader.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(0, 64)
            .Select(id => $"({id % 8},{id},{id * 10},0)")), cancellationToken: token);
        var random = new Random(seed);
        var executor = new SqlQueryExecutor(db.DataStorage, db.Catalog, db.IndexManager, db.Definitions);
        int comparedRows = 0;
        for (int round = 0; round < 1000; round++)
        {
            var isolation = round % 2 == 0 ? IsolationLevel.ReadCommitted : IsolationLevel.Snapshot;
            await using var first = await left.BeginTransactionAsync(isolation, token);
            await using var second = await right.BeginTransactionAsync(
                isolation == IsolationLevel.ReadCommitted ? IsolationLevel.Snapshot : IsolationLevel.ReadCommitted, token);
            var firstChanges = Changes(0);
            var secondChanges = Changes(32);
            await Task.WhenAll(Task.Run(() => WriteAsync(left, firstChanges), token),
                Task.Run(() => WriteAsync(right, secondChanges), token));

            await using var read = await reader.BeginTransactionAsync(isolation, token);
            var pin = isolation == IsolationLevel.ReadCommitted ? await db.Coordinator.BeginSnapshotPinAsync(token) : null;
            try
            {
                var snapshot = read.Context.PinStatementSnapshot();
                int key = random.Next(8);
                string direction = random.Next(2) == 0 ? "ASC" : "DESC";
                var request = SqlQueryRequest.FromSql($"SELECT k,id,v FROM t WHERE k={key} ORDER BY k {direction},id {direction}");
                var covered = new SqlStatementContext(snapshot, db.Coordinator).WithSession(reader);
                var heap = new SqlStatementContext(snapshot, db.Coordinator).WithSession(reader);
                ReferenceEquals(covered.Snapshot, heap.Snapshot).ShouldBeTrue();
                await using var coveredResult = (DatabaseResultSet)await executor.ExecuteAsync(request, covered, token, reader);
                await using var cursor = coveredResult.GetRowsAsync(token).GetAsyncEnumerator(token);
                var actual = new List<(int Key, int Id, int Value)>();
                if (await cursor.MoveNextAsync()) { actual.Add(Values(cursor.Current)); }
                covered.Metrics.BaseRowsFetched.ShouldBe(0);


                bool abortFirst = random.Next(5) == 0, abortSecond = random.Next(5) == 0;
                await Task.WhenAll(EndAsync(first, abortFirst), EndAsync(second, abortSecond));
                if (round % 17 == 0) { db.Coordinator.RunVersionPurgePass(token); }
                while (await cursor.MoveNextAsync()) { actual.Add(Values(cursor.Current)); }
                covered.Metrics.IndexEntriesRead.ShouldBeGreaterThanOrEqualTo(actual.Count);
                reader.ForceHeapForCoveredReads = true;
                try
                {
                    var expected = await ReadAsync(request, heap);
                    heap.Metrics.BaseRowsFetched.ShouldBe(covered.Metrics.IndexEntriesRead);
                    actual.ShouldBe(expected, $"seed={seed}, round={round}, key={key}, order={direction}");
                    comparedRows += actual.Count;
                }
                finally { reader.ForceHeapForCoveredReads = false; }

                // This SQL requires the unindexed pad column. Arithmetic on the search and
                // ordering keys prevents either an ordinary seek or an ordered index scan.
                // The independently scanned relation detects missing as well as surplus entries.
                var scan = new SqlStatementContext(snapshot, db.Coordinator).WithSession(reader);
                var scanRequest = SqlQueryRequest.FromSql($"SELECT k,id,v FROM t WHERE k+0={key} AND pad=0 " +
                    $"ORDER BY k+0 {direction},id+0 {direction}");
                var allRows = await ReadAsync(scanRequest, scan);
                scan.Metrics.AccessPath.ShouldBe("scan");
                actual.ShouldBe(allRows, $"heap scan, seed={seed}, round={round}, key={key}, order={direction}");

                async Task<List<(int Key, int Id, int Value)>> ReadAsync(SqlQueryRequest query, SqlStatementContext statement)
                {
                    await using var result = (DatabaseResultSet)await executor.ExecuteAsync(query, statement, token, reader);
                    var rows = new List<(int, int, int)>();
                    await foreach (var row in result.GetRowsAsync(token))
                    {
                        rows.Add(Values(row));
                    }
                    return rows;
                }
            }
            finally { if (pin is not null) { await db.Coordinator.RollbackAsync(pin); } }
        }
        comparedRows.ShouldBeGreaterThan(0);
        _output.WriteLine($"seed={seed}, writer transactions=2000, snapshots=1000, rows compared={comparedRows}");

        static (int, int, int) Values(DatabaseRow row)
            => ((int)row.GetValue(0)!, (int)row.GetValue(1)!, (int)row.GetValue(2)!);

        (string[] Sql, bool Savepoint, bool Undo) Changes(int start)
        {
            int id = start + random.Next(32);
            int key = random.Next(8), value = random.Next(1000000);
            string[] sql = random.Next(5) switch
            {
                0 => [$"DELETE FROM t WHERE id={id}"],
                1 => [$"UPDATE t SET k={key} WHERE id={id}"],
                2 => [$"UPDATE t SET v={value} WHERE id={id}"],
                _ => [$"DELETE FROM t WHERE id={id}", $"INSERT INTO t VALUES({key},{id},{value},0)"],
            };
            return (sql, random.Next(3) == 0, random.Next(2) == 0);
        }

        async Task WriteAsync(SqlDatabaseSession writer, (string[] Sql, bool Savepoint, bool Undo) changes)
        {
            if (changes.Savepoint) { await writer.ExecuteAsync("SAVEPOINT s", cancellationToken: token); }
            foreach (var sql in changes.Sql) { await writer.ExecuteAsync(sql, cancellationToken: token); }
            if (changes.Savepoint && changes.Undo)
            {
                await writer.ExecuteAsync("ROLLBACK TO SAVEPOINT s", cancellationToken: token);
            }
        }

        Task EndAsync(SqlDatabaseTransaction transaction, bool abort)
            => abort ? transaction.RollbackAsync(token).AsTask() : transaction.CommitAsync(token).AsTask();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A covered range visits no heap rows on a wide table")]
    public async Task ExecuteAsync_CoveredRange_ShouldMeasureWorkAgainstForcedHeap()
    {
        await using var engine = SqlDatabaseEngine.Create("covered-time", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(k INT,v INT,pad TEXT)");
        await session.ExecuteAsync("CREATE INDEX ix ON t(k) INCLUDE(v)");
        string padding = new('p', 512);
        for (int start = 0; start < 2048; start += 128)
        {
            var batch = Enumerable.Range(start, 128).Select(k => $"({k},{k * 2},'{padding}')");
            await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', batch));
        }
        await using var snapshot = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
        long[] indexTimes = new long[9], heapTimes = new long[9];
        long indexFetches = -1, heapFetches = -1, indexEntries = 0;
        for (int round = -1; round < 9; round++)
        {
            foreach (bool heap in round % 2 == 0 ? new[] { true, false } : [false, true])
            {
                session.ForceHeapForCoveredReads = heap;
                long start = Stopwatch.GetTimestamp();
                var rows = await SqlPartialIndexTests.Rows(session, "SELECT k,v FROM t WHERE k>=512 AND k<1536 ORDER BY k");
                long elapsed = Stopwatch.GetTimestamp() - start;
                rows.Length.ShouldBe(1024);
                var metrics = session.LastStatementMetrics!;
                if (heap)
                {
                    if (round >= 0) { heapTimes[round] = elapsed; }
                    heapFetches = metrics.BaseRowsFetched;
                }
                else
                {
                    if (round >= 0) { indexTimes[round] = elapsed; }
                    indexFetches = metrics.BaseRowsFetched;
                    indexEntries = metrics.IndexEntriesRead;
                }
            }
        }
        session.ForceHeapForCoveredReads = false;
        indexFetches.ShouldBe(0);
        indexEntries.ShouldBe(1024);
        heapFetches.ShouldBe(1024);
        Array.Sort(indexTimes);
        Array.Sort(heapTimes);
        _output.WriteLine($"2048 rows, 512-byte padding, 1024 results, median of 9 warmed runs. " +
            $"Index: {indexEntries} entries, {indexFetches} heap rows, {1000d * indexTimes[4] / Stopwatch.Frequency:F3} ms. " +
            $"Heap: {heapFetches} heap rows, {1000d * heapTimes[4] / Stopwatch.Frequency:F3} ms.");
    }
}

