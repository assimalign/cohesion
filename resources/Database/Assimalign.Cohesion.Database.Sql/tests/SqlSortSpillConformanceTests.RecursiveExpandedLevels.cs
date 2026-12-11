using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Expanded recursive seen levels merge and remain searchable through grant reclamation (#1789)")]
    public async Task Add_RecursiveExpandedLevels_ShouldBoundProbesAndSurviveWriteback()
    {
        // Arrange. At this grant each expanded block contains 4,096 entries.
        // Even keys are present and their absent odd neighbours have the same hash.
        const long grant = 1048576;
        const int block = 4096, pending = 777;
        await using var engine = await Create("recursive-expanded-levels", grant);
        using var statement = engine.TempSpace!.CreateStatement(67108864);
        var metrics = new SqlStatementMetrics();
        SqlHashSpillMetrics.Begin(metrics);
        var comparer = EqualityComparer<object?[]>.Create(static (left, right) => Equals(left![0], right![0]),
            static row => unchecked((int)((uint)((int)row[0]! / 2) * 2654435761U)));
        using (var index = new SqlSpillHashSet(statement, metrics, comparer, CancellationToken.None, grant))
        {
            int count = 0, pages = 0, indexProbes = 0;
            InsertUntil(block - 1);
            LevelSizes().ShouldBeEmpty();
            InsertUntil(block);
            LevelSizes().ShouldBe(new long[] { block });
            InsertUntil(2 * block);
            LevelSizes().ShouldBe(new long[] { 2 * block });
            InsertUntil(3 * block + pending);
            LevelSizes().ShouldBe(new long[] { block, 2 * block });

            BeforeRead(engine.TempSpace!, () => pages++);
            SqlRowCollector.ObserveSpill = phase => { if (phase == "hash-index-probe") { indexProbes++; } };
            try
            {
                // Act and assert. A cold probe can scan a two-page sampled interval
                // in each of the two levels, then read at most two payload pages.
                CheckRange(0, 2 * block, 6, repeatedIndexProbes: 1);
                CheckRange(2 * block, block, 6, repeatedIndexProbes: 1);
                CheckRange(3 * block, pending, 2, repeatedIndexProbes: 0);

                long competing = grant - 65536;
                metrics.ReservePlainSelectMemory(competing, grant);
                try
                {
                    // The two expanded levels survive while writeback folds the
                    // first 768 pending keys into two smaller levels, leaving nine.
                    LevelSizes().ShouldBe(new long[] { 256, 512, block, 2 * block });
                    // Without samples, a run of up to 8,192 keys takes at most 14
                    // binary seeks plus two scan pages. Only one payload can match.
                    const int fallbackPages = 4 * (14 + 2) + 2;
                    CheckRange(0, 2 * block, fallbackPages);
                    CheckRange(2 * block, block, fallbackPages);
                    CheckRange(3 * block, pending, fallbackPages);

                    // A fourth block now joins the original expanded levels using
                    // the fixed-size writer. Continue to admit and reject rows.
                    InsertUntil(4 * block + 33);
                    LevelSizes().ShouldBe(new long[] { 4 * block });
                    CheckRange(0, 4 * block + 33, 15 + 2 + 2);
                    index.Add([1]).ShouldBeTrue();
                    index.Add([1]).ShouldBeFalse();
                    metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
                }
                finally { metrics.ReleasePlainSelectMemory(competing); }
            }
            finally { SqlRowCollector.ObserveSpill = null; BeforeRead(engine.TempSpace!, null); }

            void InsertUntil(int limit)
            {
                for (; count < limit; count++) { index.Add([2 * count]).ShouldBeTrue(); }
            }

            long[] LevelSizes() => StatementRuns(engine.TempSpace!).Where(run => run.IsSealed)
                .Select(run => run.RecordCount).Order().ToArray();

            void CheckRange(int first, int length, int bound, int? repeatedIndexProbes = null)
            {
                for (int i = 0; i < 32; i++)
                {
                    int key = 2 * (first + (i * 13 % 32) * (length - 1) / 31);
                    int before = pages;
                    index.Add([key]).ShouldBeFalse();
                    (pages - before).ShouldBeInRange(1, bound);
                    if (repeatedIndexProbes is int expected)
                    {
                        // A hint revalidates one directory record and the payload.
                        // Pending keys need the payload alone.
                        int steps = indexProbes;
                        before = pages;
                        index.Contains([key]).ShouldBeTrue();
                        (indexProbes - steps).ShouldBe(expected);
                        (pages - before).ShouldBeInRange(expected + 1, expected + 2);
                    }
                    before = pages;
                    index.Contains([key + 1]).ShouldBeFalse();
                    // The same-hash miss can reject a hinted candidate first, then
                    // inspect the pending table and both levels to establish absence.
                    int missBound = repeatedIndexProbes.HasValue ? 3 + 2 * 2 + 2 : bound;
                    (pages - before).ShouldBeInRange(1, missBound);
                }
            }
        }
        metrics.HashMemoryBytes.ShouldBe(0);
        statement.PhysicalBytes.ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An impossible competing reservation leaves the recursive seen set intact (#1789)")]
    public async Task ReserveHashMemory_RecursiveHopelessYield_ShouldPreservePendingAndLevels()
    {
        // Arrange. The 304 pending keys require a new on-disk level if reclaimed.
        const long grant = 1048576;
        await using var engine = await Create("recursive-hopeless-yield", grant);
        using var statement = engine.TempSpace!.CreateStatement(67108864);
        var metrics = new SqlStatementMetrics();
        using (var index = CreateGrowingSeenSet(statement, metrics, grant))
        {
            for (int i = 0; i < 4400; i++) { index.Add([i]).ShouldBeTrue(); }
            long physical = statement.PhysicalBytes, retained = metrics.HashMemoryBytes;
            int writes = 0;
            BeforeWrite(engine.TempSpace!, () => writes++);
            try
            {
                // Act. The request itself is below the grant, but would leave
                // only one page for a set whose mandatory workspace is over 50 KiB.
                var failure = Should.Throw<SqlExecutionException>(() =>
                    metrics.ReserveHashMemory(grant - StorageTempSpace.PageSize, grant));

                // Assert. No accounting, disk or lookup state changed.
                failure.Diagnostics[0].Code.ShouldBe("CS05067");
                writes.ShouldBe(0);
                metrics.HashMemoryBytes.ShouldBe(retained);
                statement.PhysicalBytes.ShouldBe(physical);
                SqlHashSpillMetrics.For(metrics)!.SeenFilterOwner.ShouldBeSameAs(index);
                index.Contains([0]).ShouldBeTrue();
                index.Contains([4399]).ShouldBeTrue();
                index.Contains([4400]).ShouldBeFalse();
                writes.ShouldBe(0);

                // This request requires the filter, directory and expanded block
                // together. Once reclaimed, the mandatory workspace fits in 64 KiB.
                long competing = grant - 65536;
                metrics.ReserveHashMemory(competing, grant);
                try
                {
                    writes.ShouldBeGreaterThan(0);
                    index.Add([4399]).ShouldBeFalse();
                    index.Add([4400]).ShouldBeTrue();
                    index.Add([4400]).ShouldBeFalse();
                    metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
                }
                finally { metrics.ReleaseHashMemory(competing); }
            }
            finally { BeforeWrite(engine.TempSpace!, null); }
        }
        metrics.HashMemoryBytes.ShouldBe(0);
        statement.PhysicalBytes.ShouldBe(0);
        Files(engine).ShouldBe(0);
    }
}
