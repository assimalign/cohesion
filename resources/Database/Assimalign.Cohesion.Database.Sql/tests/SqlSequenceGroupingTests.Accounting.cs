using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSequenceGroupingTests
{
    // Sequence ordering retains selected candidates and their projected rows together.
    // The SELECT collector can peak higher for a narrow window. The final batch also
    // needs 272 bytes per pair of integers, even for LIMIT 1.
    [Theory(DisplayName = "Cohesion Test [Sql] - Sequence sorting: LIMIT and deep OFFSET bound ordinary and sequence INSERT SELECT peaks")]
    [InlineData(0, 0, 51_200, 59_392)]
    [InlineData(0, 1, 272, 272)]
    [InlineData(0, 2, 40_200, 46_632)]
    [InlineData(1, 0, 51_200, 63_488)]
    [InlineData(1, 1, 296, 272)]
    [InlineData(1, 2, 40_296, 49_848)]
    [InlineData(2, 0, 153_600, 145_408)]
    [InlineData(2, 1, 102_600, 82_168)]
    [InlineData(2, 2, 142_600, 131_768)]
    [InlineData(3, 0, 293_932, 295_980)]
    [InlineData(3, 1, 242_932, 222_540)]
    [InlineData(3, 2, 282_932, 280_140)]
    public async Task Execute_BoundedSequenceSortCorpus_ShouldMatchOrdinaryAndSequencePeaks(
        int shape, int window, int ordinaryPeak, int sequencePeak)
    {
        await VerifySortPeaksAsync(shape, window, 256, ordinaryPeak, sequencePeak);
        // An ungrouped sort can keep only the window. Doubling its input must fit the same grant.
        // GROUP BY and GROUPING SETS must first retain the whole input for their group state.
        if (shape < 2 && window > 0)
        {
            await VerifySortPeaksAsync(shape, window, 512, ordinaryPeak, sequencePeak);
        }
    }

    private async Task VerifySortPeaksAsync(int shape, int window, int count, int ordinaryPeak, int sequencePeak)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fifth-pass", new() { StatementMemoryBudget = Math.Max(ordinaryPeak, sequencePeak) });
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        db.Catalog.ForceValueSortForTest = true;
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await Exec(session, "CREATE SEQUENCE s");
        await Exec(session, "CREATE TABLE staging(k INT)");
        await Exec(session, "CREATE TABLE u(k INT PRIMARY KEY)");
        await Exec(session, "CREATE TABLE dim(id BIGINT, k INT)");
        string values = string.Join(",", Enumerable.Range(1, count).Reverse().Select(i => $"({i})"));
        await Exec(session, "INSERT INTO staging VALUES " + values);
        await Exec(session, "INSERT INTO u VALUES " + values);
        string clauses = " FROM staging" + (shape > 0 ? " WHERE EXISTS (SELECT 1 FROM u WHERE u.k=staging.k)" : "") +
            (shape == 2 ? " GROUP BY k" : shape == 3 ? " GROUP BY GROUPING SETS ((k), ()) HAVING GROUPING(k)=0" : "") + " ORDER BY k";
        int offset = window == 2 ? 200 : 0;
        int delivered = window == 0 ? count : 1;
        string page = window == 0 ? " LIMIT 1000000" : window == 1 ? " LIMIT 1" : " LIMIT 1 OFFSET 200";
        await Exec(session, "INSERT INTO dim SELECT CAST(k AS BIGINT), k" + clauses + page);
        var ordinaryMetrics = session.LastStatementMetrics!;
        ordinaryMetrics.PeakHashMemoryBytes.ShouldBe((long)ordinaryPeak);
        ordinaryMetrics.PeakOrderedRows.ShouldBe(offset + delivered);
        ordinaryMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        ordinaryMetrics.HashMemoryBytes.ShouldBe(0);
        await Exec(session, "DELETE FROM dim");
        int retained = 0;
        SqlPlanExecutor.SequenceCandidatesRetained = value => retained = Math.Max(retained, value);

        // Act
        try
        {
            await Exec(session, "INSERT INTO dim SELECT nextval('s'), k" + clauses + page);
            var metrics = session.LastStatementMetrics!;

            // Assert
            metrics.PeakHashMemoryBytes.ShouldBe((long)sequencePeak);
            metrics.PeakOrderedRows.ShouldBe(offset + delivered);
            metrics.PlainSelectMemoryBytes.ShouldBe(0);
            metrics.HashMemoryBytes.ShouldBe(0);
            if (shape > 0) { retained.ShouldBe(offset + delivered); }
            var rows = await Rows(session, "SELECT id,k FROM dim ORDER BY k");
            rows.Length.ShouldBe(delivered);
            for (int i = 0; i < rows.Length; i++) { rows[i].ShouldBe(new object?[] { (long)(offset + i + 1), offset + i + 1 }); }
            (await Rows(session, "SELECT nextval('s')"))[0][0].ShouldBe((long)(offset + delivered + 1));
            _output.WriteLine($"shape={shape}; window={window}; input={count}; delivered={delivered}; offset={offset}; retained={retained}; ordinary peak={ordinaryMetrics.PeakHashMemoryBytes}; sequence peak={metrics.PeakHashMemoryBytes}");
        }
        finally { SqlPlanExecutor.SequenceCandidatesRetained = null; }
    }
}
