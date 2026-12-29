using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlDmlBatchTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should keep the places of many rows in temporary files, inside the statement's memory")]
    [InlineData("UPDATE t SET b=b+1", 1)]
    // The new places wait for the unique index as well, so there are two lists.
    [InlineData("UPDATE t SET k=k+1", 2)]
    // The memory of an array counts beside the places.
    [InlineData("UPDATE t SET b=b+CARDINALITY(ARRAY[k])", 1)]
    [InlineData("DELETE FROM t", 1)]
    public async Task ExecuteAsync_ManyRows_ShouldSpillTheirPlaces(string statement, int runs)
    {
        // Arrange
        const int rows = 20000;
        const int budget = 32768;
        var folder = Directory.CreateTempSubdirectory("dml-places-");
        try
        {
            await using var engine = SqlDatabaseEngine.Create("places", new() { TempDirectory = folder.FullName, StatementMemoryBudget = budget });
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await SetupAsync(session, "CREATE TABLE t(k INT PRIMARY KEY,b INT)", $"INSERT INTO t SELECT i,0 FROM generate_series(1,{rows}) s(i)");
            long temporary = 0, reserved = 0;
            SqlPlanExecutor.BetweenDmlBatches = () =>
            {
                temporary = Math.Max(temporary, TempBytes(engine.TempSpace!));
                reserved = Math.Max(reserved, session.LastStatementMetrics?.HashMemoryBytes ?? 0);
                return Task.CompletedTask;
            };

            // Act
            long affected;
            try { affected = (await session.ExecuteAsync(statement)).AffectedCount; }
            finally { SqlPlanExecutor.BetweenDmlBatches = null; }

            // Assert
            affected.ShouldBe(rows);
            _output.WriteLine($"{statement}: {temporary} bytes of temporary files, {session.LastStatementMetrics!.PeakHashMemoryBytes} bytes of memory");
            temporary.ShouldBeInRange(runs * 8192L, runs * rows * 10L);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeInRange(budget / 4, budget);
            session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0);
            int[] expected = statement[0] == 'D' ? [0, 0] : [rows, rows];
            (await ReadAsync(session, "SELECT COUNT(*),COUNT(*) FROM t"))[0].ShouldBe(expected);
            if (statement[0] == 'U') { (await ReadAsync(session, "SELECT SUM(k),SUM(b) FROM t"))[0].ShouldBe(runs == 1 ? [200010000, rows] : [200030000, 0]); }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should refuse the statement when the places find no room")]
    [InlineData("UPDATE t SET b=b+1", false, "CS05067")]
    [InlineData("DELETE FROM t", false, "CS05067")]
    [InlineData("UPDATE t SET b=b+1", true, "CK05002")]
    [InlineData("DELETE FROM t", true, "CK05002")]
    public async Task ExecuteAsync_NoRoomForPlaces_ShouldRefuse(string statement, bool files, string code)
    {
        // Arrange: without temporary files the statement's memory is the limit, with them their quota.
        var folder = Directory.CreateTempSubdirectory("dml-refusal-");
        try
        {
            var options = new SqlDatabaseEngineOptions { StatementTempSpaceQuota = 0, StatementMemoryBudget = 16384 };
            if (files) { options.TempDirectory = folder.FullName; }
            await using var engine = SqlDatabaseEngine.Create("refusal", options);
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await using var other = await database.CreateSessionAsync();
            await SetupAsync(session, "CREATE TABLE t(k INT PRIMARY KEY,b INT)", "INSERT INTO t SELECT i,0 FROM generate_series(1,20000) s(i)", "BEGIN");
            int batches = 0;
            SqlPlanExecutor.BetweenDmlBatches = () => { batches++; return Task.CompletedTask; };

            // Act
            DatabaseException failure;
            try { failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(statement).AsTask()); }
            finally { SqlPlanExecutor.BetweenDmlBatches = null; }

            // Assert: it ends in the search, so nothing was written and no row is locked.
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
            batches.ShouldBe(0);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            other.LockTimeout = TimeSpan.FromMilliseconds(500);
            (await other.ExecuteAsync("UPDATE t SET b=2 WHERE k<=100")).AffectedCount.ShouldBe(100);
            (await session.ExecuteAsync(statement + " WHERE k>19900")).AffectedCount.ShouldBe(100);
            await SetupAsync(session, "COMMIT");
            (await ReadAsync(session, "SELECT COUNT(*) FROM t WHERE b=0"))[0][0].ShouldBe(19800);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Row places: Should come back in the order they were added")]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(5000, false)]
    [InlineData(1, true)]
    [InlineData(15000, true)]
    [InlineData(60000, true)]
    public async Task Read_AddedPlaces_ShouldKeepOrder(int count, bool files)
    {
        // Arrange: neighbors, far jumps both ways and the ends of the range.
        var folder = Directory.CreateTempSubdirectory("row-places-");
        try
        {
            var random = new Random(count);
            var expected = new List<ulong>();
            for (int i = 0; i < count; i++)
            {
                expected.Add(random.Next(8) switch
                {
                    0 => 0,
                    1 => ulong.MaxValue,
                    2 => (ulong)random.NextInt64() << 1,
                    3 => (ulong)random.Next(1000),
                    _ => (i == 0 ? 0 : expected[i - 1]) + 1,
                });
            }
            await using var engine = SqlDatabaseEngine.Create("list", new() { TempDirectory = folder.FullName });
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            var metrics = new SqlStatementMetrics();

            // Act
            var actual = new List<ulong>[2];
            bool spilled;
            using (var places = new SqlRowPlaces(metrics, files ? 65536 : 1024 * 1024, files ? session : null))
            {
                foreach (ulong place in expected) { places.Add(new SqlRowId(place), CancellationToken.None); }
                places.Complete(CancellationToken.None);
                spilled = places.IsSpilled;
                places.Count.ShouldBe(count);
                for (int pass = 0; pass < 2; pass++)
                {
                    actual[pass] = [];
                    using var reader = places.Read();
                    while (reader.TryRead(out var place, CancellationToken.None)) { actual[pass].Add(place.Number); }
                    reader.TryRead(out _, CancellationToken.None).ShouldBeFalse();
                }
                metrics.HashMemoryBytes.ShouldBeInRange(1, files ? 16384 : 1024 * 1024);
            }
            long left = TempBytes(engine.TempSpace!);
            SqlHashSpillMetrics.DetachJoinTemp(metrics)?.Dispose();

            // Assert
            left.ShouldBe(0);
            actual[0].ShouldBe(expected);
            actual[1].ShouldBe(expected);
            spilled.ShouldBe(files && count > 1);
            metrics.HashMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - UPDATE batches: Should let checkpoints bound the journal of a large statement")]
    public async Task ExecuteAsync_JournalLimit_ShouldAllowCheckpointsBetweenBatches()
    {
        // Arrange
        const long limit = 2 * 1024 * 1024;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("journal", new() { CheckpointJournalSize = limit / 4, JournalSizeLimit = limit });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE t(k INT,v TEXT)", "INSERT INTO t SELECT i,RPAD('v',1024,'v') FROM generate_series(1,12000) s(i)");
        long peak = 0;
        SqlPlanExecutor.BetweenDmlBatches = () =>
        {
            peak = Math.Max(peak, database.DataStorage.JournalLength);
            return Task.CompletedTask;
        };

        // Act
        long updated;
        try { updated = (await session.ExecuteAsync("UPDATE t SET k=k+1", cancellationToken: deadline.Token)).AffectedCount; }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert: one bracket alone writes more than 12 MiB of new rows.
        updated.ShouldBe(12000);
        _output.WriteLine($"Peak journal length {peak} bytes");
        peak.ShouldBeLessThanOrEqualTo(limit + 2 * 1024 * 1024);
        (await ReadAsync(session, "SELECT MIN(k),MAX(k),COUNT(*) FROM t"))[0].ShouldBe([2, 12001, 12000]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should let go of the rows of each batch")]
    [InlineData("UPDATE t SET k=k+1")]
    [InlineData("DELETE FROM t")]
    public async Task ExecuteAsync_ManyBatches_ShouldKeepNoRow(string statement)
    {
        // Arrange: a partial index notes for each row whether it holds it.
        await using var engine = SqlDatabaseEngine.Create("rows", new() { StatementMemoryBudget = fourRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE t(k INT,v INT,a INT,n INT)", "CREATE UNIQUE INDEX some ON t(k) WHERE v>0",
            "INSERT INTO t SELECT i,i%2,0,0 FROM generate_series(1,400) s(i)");
        var decoded = new List<WeakReference>();
        int batches = 0, alive = 0;
        SqlPlanExecutor.RowDecoded = row => decoded.Add(new WeakReference(row));
        SqlPlanExecutor.BetweenDmlBatches = () =>
        {
            if (++batches % 90 == 0)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                alive = Math.Max(alive, decoded.FindAll(row => row.IsAlive).Count);
            }
            return Task.CompletedTask;
        };

        // Act
        long affected;
        try { affected = (await session.ExecuteAsync(statement)).AffectedCount; }
        finally
        {
            SqlPlanExecutor.BetweenDmlBatches = null;
            SqlPlanExecutor.RowDecoded = null;
        }

        // Assert
        affected.ShouldBe(400);
        batches.ShouldBeGreaterThanOrEqualTo(100);
        decoded.Count.ShouldBeGreaterThanOrEqualTo(800);
        alive.ShouldBeLessThan(40);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should confirm their pending commits between two batches")]
    [InlineData("UPDATE t SET b=b+1")]
    [InlineData("DELETE FROM t")]
    public async Task ExecuteAsync_PendingCommits_ShouldBeConfirmedBetweenBatches(string statement)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("confirm", new()
        {
            StorageStrategy = new CrashCaptureSqlStorageStrategy(),
            StatementMemoryBudget = fourRowBudget,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, _setup);
        var journal = database.DataStorage.WriteAheadJournal;

        foreach (var (limit, confirms) in new[] { (long.MaxValue, false), (1L, true) })
        {
            await SetupAsync(session, "BEGIN");
            database.DataStorage.PendingCommitByteLimit = limit;
            var confirmed = new List<bool>();
            SqlPlanExecutor.BetweenDmlBatches = () => { confirmed.Add(journal.DurableLsn == journal.LastLsn); return Task.CompletedTask; };

            // Act
            try { await session.ExecuteAsync(statement); }
            finally { SqlPlanExecutor.BetweenDmlBatches = null; }

            // Assert
            confirmed.ShouldBe([confirms, confirms, confirms]);
            await SetupAsync(session, "ROLLBACK");
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_bytes")]
    private static extern ref long TempBytes(StorageTempSpace space);
}
