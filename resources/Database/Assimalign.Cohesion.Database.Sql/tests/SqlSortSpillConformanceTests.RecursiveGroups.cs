using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - A small group in a recursive graph preserves bounded duplicate probes (#1789)")]
    [InlineData(262144L)]
    [InlineData(16777216L)]
    public async Task ExecuteAsync_RecursiveGroupedGraph_ShouldPreserveBoundedSeenProbes(long grant)
    {
        // Arrange. g8 produces two distinct edges per vertex.
        const int vertices = 100000, probes = 1000;
        const string sql = "WITH RECURSIVE r(n) AS (SELECT CAST(0 AS BIGINT) UNION " +
            "SELECT (r.n*2+g.v) % 100000 FROM r CROSS JOIN (SELECT v FROM g8 GROUP BY v) g) " +
            "SELECT COUNT(*), SUM(n) FROM r";
        var token = CancellationToken.None;
        await using var engine = await CreateWindowAsync("recursive-group-hits", grant);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE g8(v BIGINT)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO g8 VALUES (0),(1),(0),(1),(0),(1),(0),(1)", cancellationToken: token);
        SqlStatementMetrics? metrics = null;
        SqlStatementMetrics.AfterMemoryReservation = (current, _) =>
        {
            metrics = current;
            SqlStatementMetrics.AfterMemoryReservation = null;
        };
        long reads = 0, maximum = 0;
        int hits = 0;
        SqlPlanExecutor.RecursiveProgress = (_, _, rows) =>
        {
            if (rows != vertices || SqlHashSpillMetrics.For(metrics!)?.SeenFilterOwner is not { } seen) { return; }
            // Sample the query's own index after its last vertex and before its final generation drains.
            BeforeRead(engine.TempSpace!, () => reads++);
            try
            {
                for (int i = 0; i < probes; i++)
                {
                    long key = (i * 173 % probes) * (vertices - 1L) / (probes - 1);
                    long before = reads;
                    if (seen.Contains([key])) { hits++; }
                    maximum = Math.Max(maximum, reads - before);
                }
            }
            finally { BeforeRead(engine.TempSpace!, null); }
        };
        try
        {
            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
            var answer = (await Rows(result, token)).Single();

            // Assert. 390 complete 256-entry blocks occupy four levels. Each sampled interval
            // and the matching payload can span two pages. With 16 MiB only the payload is read.
            answer.Cells.ShouldBe([100000L, 4999950000m]);
            hits.ShouldBe(probes);
            reads.ShouldBeGreaterThanOrEqualTo(probes);
            maximum.ShouldBeLessThanOrEqualTo(grant == 262144 ? 10L : 2L);
            _output.WriteLine($"RECURSIVE_GROUP_HITS|grant={grant}|probes={hits}|pages={reads}|maximum={maximum}");
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(800000);
            session.LastStatementMetrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
            session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        }
        finally { SqlPlanExecutor.RecursiveProgress = null; SqlStatementMetrics.AfterMemoryReservation = null; }
        Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A recursive term with many groups reclaims the seen set's optional memory (#1789)")]
    public async Task ExecuteAsync_RecursiveGroupUnderPressure_ShouldClaimSeenMemory()
    {
        // Arrange. The anchor spills first. The derived table builds all groups, then LIMIT
        // gives the recursive join one row, so the next generation consists entirely of duplicates.
        const long grant = 262144;
        const int anchors = 4096, groups = 192;
        string sql = "WITH RECURSIVE r(n) AS (SELECT v FROM seeds UNION " +
            $"SELECT r.n+g.v FROM (SELECT v FROM seeds WHERE v<{groups} GROUP BY v ORDER BY v LIMIT 1) g " +
            "CROSS JOIN r) SELECT COUNT(*),SUM(n) FROM r";
        var token = CancellationToken.None;
        await using var engine = await CreateWindowAsync("recursive-group-pressure", grant);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE seeds(v BIGINT)", cancellationToken: token);
        for (int start = 0; start < anchors; start += 128)
        {
            var values = string.Join(",", Enumerable.Range(start, 128).Select(i => $"({i})"));
            await session.ExecuteAsync("INSERT INTO seeds VALUES " + values, cancellationToken: token);
        }
        long optional = 0, peakAfterYield = 0;
        SqlStatementMetrics? metrics = null;
        SqlStatementMetrics.AfterMemoryReservation = (current, _) =>
        {
            metrics = current;
            if (optional > 0 && SqlHashSpillMetrics.For(current)?.SeenFilterOwner is null)
            { peakAfterYield = Math.Max(peakAfterYield, current.HashMemoryBytes); }
        };
        SqlPlanExecutor.RecursiveProgress = (_, _, rows) =>
        {
            if (rows == anchors)
            { optional = SqlHashSpillMetrics.For(metrics!)?.SeenFilterOwner?.OptionalMemoryBytes ?? 0; }
        };
        try
        {
            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
            var answer = (await Rows(result, token)).Single();

            // Assert. The successful blocker exceeds the maximum charge possible while
            // retaining the anchor's index reservation. The ledger drains after the group.
            answer.Cells.ShouldBe([4096L, 8386560m]);
            optional.ShouldBeGreaterThan(0);
            peakAfterYield.ShouldBeGreaterThan(grant - optional);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
            session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
            _output.WriteLine($"RECURSIVE_GROUP_PRESSURE|groups={groups}|optional={optional}|charged={peakAfterYield}");
        }
        finally { SqlPlanExecutor.RecursiveProgress = null; SqlStatementMetrics.AfterMemoryReservation = null; }
        Files(engine).ShouldBe(0);
    }
}
