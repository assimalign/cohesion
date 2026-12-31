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

using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapAcceptance;
using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapPool;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Indexed window partition live heap stays within the grant plus 64 KiB and rejects retaining rows (#1789)")]
    [InlineData("PARTITION BY 0 ORDER BY id/8", 33642400L, 543543712L)]
    [InlineData("ORDER BY id/8", 33642400L, 543543712L)]
    [InlineData("", 536346624L, 34351349760L)]
    public async Task ExecuteAsync_WindowPartitionLiveHeap_ShouldRejectRetainedRowMutant(string ordering, long smallSum, long largeSum)
    {
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, ExecuteAsync_WindowPartitionLiveHeap_ShouldRejectRetainedRowMutant,
                ordering, smallSum, largeSum);
            return;
        }

        // Arrange. Archived b135bfb6 refused both populations with CS05079 at this grant.
        // At 64 MiB it examined all 4,096 rows and returned the sums pinned below.
        const long grant = 262144;
        var token = CancellationToken.None;
        var builder = SqlDatabaseEngine.CreateBuilder("partition-heap");
        builder.Options.RootPath = Path.Combine(_root, "partition-heap");
        builder.Options.StatementMemoryBudget = grant;
        builder.Options.StatementTempSpaceQuota = 67108864;
        builder.Options.BufferPoolCapacity = 1048576;
        await using var engine = await builder.BuildAsync(token);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await session.ExecuteAsync("CREATE TABLE t(id INT,note TEXT)", cancellationToken: token);
        for (int first = 0; first < 4096; first += 64)
        {
            await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(first, 64)
                .Select(i => $"({i},RPAD('x',240,'x'))")), cancellationToken: token);
        }
        using var pool = new HashPoolEvents();
        using var lease = new WindowPoolLease();
        await using var batch = new Batch(pool, _output, nameof(ExecuteAsync_WindowPartitionLiveHeap_ShouldRejectRetainedRowMutant));
        var samples = new Sample<long>[2, 3];
        foreach (var (population, count, expected) in new[] { (0, 1024, smallSum), (1, 4096, largeSum) })
        {
            string sql = ordering.Length == 0
                ? $"SELECT id,LENGTH(note),SUM(id) OVER(),MAX(id) OVER(),STRING_AGG('','' ORDER BY note,id DESC) OVER() FROM t WHERE id<{count}"
                : $"SELECT id,LENGTH(note),SUM(id+0) OVER w,MIN(id) OVER w,STRING_AGG('','' ORDER BY note,id DESC) OVER({ordering} ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM t WHERE id<{count} WINDOW w AS({ordering} GROUPS BETWEEN 3 PRECEDING AND 5 FOLLOWING EXCLUDE TIES)";
            await WarmWindowHeapAsync(session, sql);
            foreach (int mutant in new[] { 0, 1, 2 })
            {
                // Act. Include the in-memory prefix handoff, index construction and active frame.
                var sample = await batch.MeasureAsync($"rows={count}|mutant={mutant}", async readHeap =>
                {
                    lease.Drain(pool);
                    var retained = new List<object>();
                    long before = readHeap(), peak = before;
                    int completed = 0, appended = 0, drained = 0, merges = 0, sortRows = 0;
                    bool indexed = false, sortingFrame = false;
                    SqlRowCollector.ObserveSpill = phase =>
                    {
                        if (phase == "window-partition-sealed") { indexed = true; }
                        if (phase == "window-key-sorting" && indexed) { sortingFrame = true; }
                        if (phase == "window-keys") { sortingFrame = false; }
                    };
                    SqlRowCollector.ObserveBuffer = (phase, value) =>
                    {
                        bool measure = phase switch
                        {
                            "window-partition-drain" => ++drained == 1,
                            "window-partition-append" => (++appended & 255) == 0,
                            "window-partition-row" => (++completed & 255) == 0,
                            "window-partition-merge" => (++merges & 31) == 1,
                            "window-decoded" when sortingFrame => (++sortRows & 255) == 0,
                            _ => false,
                        };
                        if (phase == "window-partition-row" && mutant == 1 ||
                            phase == "window-decoded" && sortingFrame && mutant == 2)
                        { retained.Add(value); }
                        if (measure) { peak = Math.Max(peak, readHeap()); }
                    };
                    long total = 0;
                    try
                    {
                        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
                        await foreach (var row in result.GetRowsAsync(token)) { total += Convert.ToInt64(row.GetValue(2)); }
                    }
                    finally { SqlRowCollector.ObserveBuffer = null; SqlRowCollector.ObserveSpill = null; }
                    GC.KeepAlive(retained);
                    retained.Clear(); retained.Capacity = 0;
                    long measured = peak - Math.Min(before, readHeap());

                    // Assert
                    total.ShouldBe(expected); completed.ShouldBe(count); sortRows.ShouldBe(count);
                    drained.ShouldBeGreaterThan(0); (drained + appended).ShouldBe(count);
                    if (ordering.Length != 0) { merges.ShouldBeGreaterThan(0); }
                    session.LastStatementMetrics!.RecordsExamined.ShouldBe(4096);
                    session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
                    TempBytes(engine.TempSpace!).ShouldBe(0);
                    _output.WriteLine($"PARTITION_HEAP|rows={count}|mutant={mutant}|peak={measured}");
                    return measured;
                });
                samples[population, mutant] = sample;
                await batch.CheckAsync(() => mutant == 0
                    ? [Ceiling("partition peak", sample.Value, grant + 65536, sample.Term)]
                    : [Floor("retained rows", sample.Value, grant + 65536, sample.Term, true)], () =>
                {
                    if (mutant == 0) { sample.Value.ShouldBeLessThanOrEqualTo(grant + 65536); }
                    else { sample.Value.ShouldBeGreaterThan(grant + 65536); }
                });
            }
        }
        foreach (int mutant in new[] { 0, 1, 2 })
        {
            var small = samples[0, mutant];
            var large = samples[1, mutant];
            await batch.CheckAsync(() => mutant == 0
                ? [Ceiling("partition growth", large.Value - small.Value, 131072, large.Term + small.Term, true)]
                : [Floor("retained row growth", large.Value - small.Value, 131072, large.Term + small.Term)], () =>
            {
                if (mutant == 0) { (large.Value - small.Value).ShouldBeLessThan(131072); }
                else { (large.Value - small.Value).ShouldBeGreaterThanOrEqualTo(131072); }
            });
        }
        await batch.CompleteAsync();
    }
}
