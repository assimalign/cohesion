using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Recursive seen misses avoid disk reads and yield their filter to another owner (#1789)")]
    [InlineData(262144L)]
    [InlineData(16777216L)]
    public async Task Contains_RecursiveSeenFilter_ShouldBoundReadsAndYieldItsGrant(long grant)
    {
        // Arrange. Adjacent integers have the same hash but remain distinct SQL keys.
        await using var engine = await Create("recursive-seen-filter", grant);
        using var statement = engine.TempSpace!.CreateStatement(67108864);
        var metrics = new SqlStatementMetrics();
        SqlHashSpillMetrics.Begin(metrics);
        var comparer = EqualityComparer<object?[]>.Create((left, right) => Equals(left![0], right![0]),
            row => unchecked(((int)row[0]! / 2) * 16777619));
        using var index = new SqlSpillHashSet(statement, metrics, comparer, CancellationToken.None, grant);
        for (int i = 0; i < 4096; i++) { index.Add([i]).ShouldBeTrue(); }
        long reads = 0;
        BeforeRead(engine.TempSpace!, () => reads++);

        // Act. Probe other hashes, then force a competing owner to reclaim the filter.
        try
        {
            for (int i = 100000; i < 100256; i++) { index.Contains([i]).ShouldBeFalse(); }
            // Assert. Unfiltered lookup needs at least a page per miss in this run.
            reads.ShouldBeLessThan(16);
            long competing = grant - metrics.HashMemoryBytes + 1;
            metrics.ReservePlainSelectMemory(competing, grant);
            try
            {
                index.Add([4095]).ShouldBeFalse();
                index.Add([4097]).ShouldBeTrue();
                index.Contains([4096]).ShouldBeFalse();
                index.Contains([4097]).ShouldBeTrue();
                metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
            }
            finally { metrics.ReleasePlainSelectMemory(competing); }
        }
        finally { BeforeRead(engine.TempSpace!, null); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Duplicate recursive candidates have bounded hit work across the growing seen set (#1789)")]
    [InlineData(262144L)]
    [InlineData(16777216L)]
    public async Task Add_RecursiveSeenHits_ShouldBoundPageReadsAndSurviveGrantRevocation(long grant)
    {
        // Arrange. 255 complete 256-row blocks occupy eight levels at the small grant.
        const int population = 65280, probes = 1000;
        await using var engine = await Create("growing-hits", grant);
        using var statement = engine.TempSpace!.CreateStatement(67108864);
        var metrics = new SqlStatementMetrics();
        using (var index = CreateGrowingSeenSet(statement, metrics, grant))
        {
            for (int i = 0; i < population; i++) { index.Add([i]).ShouldBeTrue(); }
            int levels = StatementRuns(engine.TempSpace!).Count(run => run.IsSealed);
            if (grant == 262144) { levels.ShouldBeGreaterThanOrEqualTo(3); }
            long reads = 0, maximum = 0;
            BeforeRead(engine.TempSpace!, () => reads++);
            try
            {
                // Act. Permute 1,000 evenly spaced keys, including both endpoints.
                for (int i = 0; i < probes; i++)
                {
                    long before = reads;
                    index.Add([ProbeKey(i)]).ShouldBeFalse();
                    maximum = Math.Max(maximum, reads - before);
                }
            }
            finally { BeforeRead(engine.TempSpace!, null); }

            // Assert. One sparse interval per level can straddle two pages. The
            // larger grant can locate a pending key in memory or select one
            // on-disk index record. The matching payload can span two pages.
            long indexPages = grant == 262144 ? 2L * levels : Math.Min(1, levels);
            long perHit = indexPages + 2;
            _output.WriteLine($"RECURSIVE_HITS|grant={grant}|levels={levels}|probes={probes}|pages={reads}|maximum={maximum}|bound={perHit}");
            maximum.ShouldBeLessThanOrEqualTo(perHit);
            reads.ShouldBeGreaterThanOrEqualTo(probes);

            long retained = metrics.HashMemoryBytes;
            long competing = grant - retained + 1;
            metrics.ReservePlainSelectMemory(competing, grant);
            try
            {
                (metrics.HashMemoryBytes - competing).ShouldBeLessThan(retained);
                for (int i = 0; i < probes; i++) { index.Add([ProbeKey(i)]).ShouldBeFalse(); }
                index.Add([population]).ShouldBeTrue();
                index.Add([population]).ShouldBeFalse();
                metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
            }
            finally { metrics.ReleasePlainSelectMemory(competing); }
        }
        metrics.HashMemoryBytes.ShouldBe(0);
        statement.PhysicalBytes.ShouldBe(0);

        static int ProbeKey(int i) => (int)((i * 173 % probes) * (long)(population - 1) / (probes - 1));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A growing recursive hit revalidates its routed index and payload pages (#1789)")]
    [InlineData(262144L, true)]
    [InlineData(262144L, false)]
    [InlineData(16777216L, false)]
    public async Task Add_RecursiveSeenHitAfterDamage_ShouldRejectCorruptPage(long grant, bool damageIndex)
    {
        // Arrange. Key zero is first in the payload and in any sealed level.
        await using var engine = await Create("growing-damage", grant);
        using var statement = engine.TempSpace!.CreateStatement(67108864);
        var metrics = new SqlStatementMetrics();
        using (var index = CreateGrowingSeenSet(statement, metrics, grant))
        {
            for (int i = 0; i < 8192; i++) { index.Add([i]).ShouldBeTrue(); }
            index.Add([0]).ShouldBeFalse();
            var run = StatementRuns(engine.TempSpace!).Single(candidate => candidate.IsSealed == damageIndex);
            var handle = Handle(run);
            byte[] checksum = new byte[1];
            RandomAccess.Read(handle, checksum, 28).ShouldBe(1);
            checksum[0] ^= 1;
            RandomAccess.Write(handle, checksum, 28);

            // Act
            var failure = Should.Throw<StorageTempException>(() => index.Add([0]));

            // Assert
            failure.Code.ShouldBe(StorageTempException.DamageCode);
        }
        metrics.HashMemoryBytes.ShouldBe(0);
        statement.PhysicalBytes.ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A failed recursive seen-set writeback preserves the quota error on later probes (#1789)")]
    public async Task Add_RecursiveSeenWritebackFailure_ShouldPreserveQuotaCause()
    {
        // Arrange. All 400 integer payloads fit on one page. Reclaiming the
        // expanded pending block needs another page for the first 256 index keys.
        const long grant = 16777216;
        await using var engine = await Create("growing-writeback-quota", grant);
        using var statement = engine.TempSpace!.CreateStatement(StorageTempSpace.PageSize);
        var metrics = new SqlStatementMetrics();
        using (var index = CreateGrowingSeenSet(statement, metrics, grant))
        {
            for (int i = 0; i < 400; i++) { index.Add([i]).ShouldBeTrue(); }
            index.Contains([399]).ShouldBeTrue();
            statement.PhysicalBytes.ShouldBe(StorageTempSpace.PageSize);

            // Act
            long competing = grant - metrics.HashMemoryBytes + 1;
            var failure = Should.Throw<StorageTempException>(() => metrics.ReservePlainSelectMemory(competing, grant));

            // Assert. A lost pending key must never be reported as a fresh row.
            failure.Code.ShouldBe("CK05002");
            Should.Throw<StorageTempException>(() => index.Contains([399])).ShouldBeSameAs(failure);
            Should.Throw<StorageTempException>(() => index.Add([399])).ShouldBeSameAs(failure);
            metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
        }
        metrics.HashMemoryBytes.ShouldBe(0);
        statement.PhysicalBytes.ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    private static SqlSpillHashSet CreateGrowingSeenSet(StorageTempStatement statement, SqlStatementMetrics metrics, long grant)
    {
        SqlHashSpillMetrics.Begin(metrics);
        // An odd multiplier spreads keys across partitions without hash collisions;
        // each successful lookup has exactly one matching payload to validate.
        var comparer = EqualityComparer<object?[]>.Create(static (left, right) => Equals(left![0], right![0]),
            static row => unchecked((int)((uint)(int)row[0]! * 2654435761U)));
        return new SqlSpillHashSet(statement, metrics, comparer, CancellationToken.None, grant);
    }

    private const string recursiveDelivery = "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<4096) SELECT n FROM r";
    private const string recursiveCount = "WITH RECURSIVE r(n) AS (SELECT 1 UNION SELECT n+1 FROM r WHERE n<1500) SELECT COUNT(*),SUM(n) FROM r";

    [Fact(DisplayName = "Cohesion Test [Sql] - Recursive output spools feed and drain a complete window stage (#1789)")]
    public async Task ExecuteAsync_RecursiveWindowInput_ShouldDeliverAllRankedRows()
    {
        // Arrange. At 262144 bytes the archive refused CS05067 with zero examined
        // records. Its 16 MiB execution returned all 4096 rows in encounter order.
        const string sql = "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<4096) " +
            "SELECT n,ROW_NUMBER() OVER (ORDER BY n DESC) FROM r";
        var token = CancellationToken.None;
        await using var engine = await CreateWindowAsync("recursive-window", 262144, quota: 67108864);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        session.Database.Catalog.ForceRowWindowsForTest = true;

        // Act
        int count = 0;
        await using (var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token))
        {
            await foreach (var row in result.GetRowsAsync(token))
            {
                Convert.ToInt32(row.GetValue(0)).ShouldBe(++count);
                Convert.ToInt32(row.GetValue(1)).ShouldBe(4097 - count);
            }
        }

        // Assert
        count.ShouldBe(4096);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cancellation of a spilled recursive generation releases its frontier and UNION seen index (#1789)")]
    public async Task ExecuteAsync_RecursiveFrontierCancellation_ShouldReleaseBothOwners()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        await using var engine = await CreateWindowAsync("recursive-cancel", 262144, quota: 67108864);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        SqlRowCollector.ObserveSpill = phase =>
        {
            if (phase == "recursive-sealed") { cancellation.Cancel(); }
        };
        try
        {
            // Act
            await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(recursiveCount,
                cancellationToken: cancellation.Token));

            // Assert
            cancellation.IsCancellationRequested.ShouldBeTrue();
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0);
            Files(engine).ShouldBe(0);
        }
        finally { SqlRowCollector.ObserveSpill = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Recursive frontier damage preserves the original refusal and releases both temp runs (#1789)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RecursiveFrontierDamage_ShouldPreserveRefusal(bool damageIndex)
    {
        // Arrange. The archived breadth query first refused CS05067 while reading
        // its anchor. At 16 MiB both generations completed and examined 8192 records.
        var token = CancellationToken.None;
        await using var engine = await CreateWindowAsync("recursive-damage", 262144, quota: 67108864);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        await SqlRecursiveSpillCorpus.SeedAsync(session);
        string sql = SqlRecursiveSpillCorpus.Statements().Single(item => item.Name == "breadth").Sql;
        bool damaged = false;
        SqlRowCollector.ObserveSpill = phase =>
        {
            if (damaged || phase != "recursive-sealed") { return; }
            var run = StatementRuns(engine.TempSpace!).Single(run => run.RecordCount == SqlRecursiveSpillCorpus.Population
                && (run.MaximumRecordLength == sizeof(long)) == damageIndex);
            System.IO.RandomAccess.Write(Handle(run), new byte[] { 255 }, 0);
            damaged = true;
        };
        try
        {
            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql, cancellationToken: token));

            // Assert
            damaged.ShouldBeTrue();
            failure.Diagnostics[0].Code.ShouldBe("CS05067");
            failure.Diagnostics[0].Message.ShouldBe("The statement memory budget of 262144 bytes was exceeded.");
            var original = failure;
            while (original.InnerException is DatabaseException inner) { original = inner; }
            original.Data[nameof(SqlRecursiveSpool)].ShouldBeOfType<StorageTempException>().Code.ShouldBe("CK05004");
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0);
            Files(engine).ShouldBe(0);
        }
        finally { SqlRowCollector.ObserveSpill = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Recursive result cursors and files follow their result, session and engine owners (#1789)")]
    [InlineData("result")]
    [InlineData("session")]
    [InlineData("engine")]
    public async Task GetRowsAsync_RecursiveResult_ShouldReleaseAtEachOwner(string owner)
    {
        // Arrange. Archived 79c035a5 returned 1..4096 in order at 16 MiB and
        // refused CS05067 at 262144 bytes with either zero or 64 MiB of temp.
        var token = CancellationToken.None;
        await using var engine = await CreateWindowAsync("recursive-" + owner, 262144, quota: 67108864);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        await using var a = (SqlSpilledResultSet)await session.ExecuteAsync(recursiveDelivery, cancellationToken: token);
        await using var b = (SqlSpilledResultSet)await session.ExecuteAsync(recursiveDelivery, cancellationToken: token);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
        long both = TempBytes(engine.TempSpace!);
        both.ShouldBeGreaterThan(0);

        // Act. Abandon one reader and then rewind the same result while the other
        // result and its reader are still live.
        await using var other = b.GetRowsAsync(token).GetAsyncEnumerator(token);
        (await other.MoveNextAsync()).ShouldBeTrue();
        await using (var early = a.GetRowsAsync(token).GetAsyncEnumerator(token))
        {
            (await early.MoveNextAsync()).ShouldBeTrue();
            Convert.ToInt32(early.Current.GetValue(0)).ShouldBe(1);
            ReaderBytes(a).ShouldBeGreaterThan(0);
        }
        ReaderBytes(a).ShouldBe(0);
        ReaderBytes(b).ShouldBeGreaterThan(0);
        TempBytes(engine.TempSpace!).ShouldBe(both);
        int count = 0;
        long total = 0;
        await foreach (var row in a.GetRowsAsync(token))
        {
            int value = Convert.ToInt32(row.GetValue(0));
            value.ShouldBe(++count);
            total += value;
        }
        if (owner == "engine") { await engine.DisposeAsync(); }
        else if (owner == "session") { await session.DisposeAsync(); }
        else
        {
            await a.DisposeAsync();
            TempBytes(engine.TempSpace!).ShouldBe(both / 2);
            (await other.MoveNextAsync()).ShouldBeTrue();
            Convert.ToInt32(other.Current.GetValue(0)).ShouldBe(2);
            await b.DisposeAsync();
        }

        // Assert
        count.ShouldBe(4096);
        total.ShouldBe(8390656);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
        await Should.ThrowAsync<ObjectDisposedException>(async () => await other.MoveNextAsync());
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Recursive work-table and UNION seen runs use no client result slot (#1789)")]
    public async Task ExecuteAsync_RecursiveUnion_ShouldRunWithEveryClientSlotHeld()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = await CreateWindowAsync("recursive-slots", 262144, quota: 67108864);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        var held = new List<SqlSpilledResultSet>();
        try
        {
            for (int index = 0; index < SqlSpillLifetime.MaximumResultsPerSession; index++)
            { held.Add((SqlSpilledResultSet)await session.ExecuteAsync(recursiveDelivery, cancellationToken: token)); }
            long before = TempBytes(engine.TempSpace!);

            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(recursiveCount, cancellationToken: token);
            var rows = await Rows(result);

            // Assert. The 16 MiB archive produced the same aggregate with zero records examined.
            rows.Length.ShouldBe(1);
            rows[0].Cells[0].ShouldBe(1500L);
            Convert.ToInt64(rows[0].Cells[1]).ShouldBe(1125750L);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
            session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(before);
        }
        finally { foreach (var result in held) { await result.DisposeAsync(); } }
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }
}
