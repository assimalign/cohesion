using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Spilled groups and sliding windows retain floating precision, order and special values")]
    public async Task ExecuteAsync_FloatingAggregateSpill_ShouldReplayInInputOrder()
    {
        await using var engine = await CreateWindowAsync("floating-spill", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT,g INT,r REAL,d DOUBLE PRECISION)");
        const string positive = "CAST('Infinity' AS REAL),CAST('Infinity' AS DOUBLE PRECISION)";
        const string negative = "CAST('-Infinity' AS REAL),CAST('-Infinity' AS DOUBLE PRECISION)";
        const string nan = "CAST('NaN' AS REAL),CAST('NaN' AS DOUBLE PRECISION)";
        string[][] triples =
        [
            ["16777216,9007199254740992", "1,1", "-16777216,-9007199254740992"],
            ["16777216,CAST('1.0000000000000002' AS DOUBLE PRECISION)", "16777218,NULL", "NULL,NULL"],
            [positive, "1,1", "NULL,NULL"],
            [negative, "1,1", "NULL,NULL"],
            [positive, negative, "NULL,NULL"],
            [nan, "1,1", "NULL,NULL"],
            ["NULL,NULL", "NULL,NULL", "NULL,NULL"],
        ];
        object?[][] expected =
        [
            [0f, 0d, 1d / 3, 0d],
            [33554432f, 1.0000000000000002d, 16777217d, 1.0000000000000002d],
            [float.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity],
            [float.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity],
            [float.NaN, double.NaN, double.NaN, double.NaN],
            [float.NaN, double.NaN, double.NaN, double.NaN],
            [null, null, null, null],
        ];
        const int groups = 2100;
        for (int start = 0; start < groups; start += 70)
        {
            var values = Enumerable.Range(start, 70).SelectMany(g => triples[g % triples.Length]
                .Select((pair, i) => $"({3 * g + i},{g},{pair})"));
            await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', values), cancellationToken: CancellationToken.None);
        }

        foreach (string sql in new[]
        {
            "SELECT g,SUM(r) FILTER (WHERE id>=0),SUM(d),AVG(r),AVG(d) FROM t GROUP BY g",
            "SELECT id,SUM(r) FILTER (WHERE id>=0) OVER w,SUM(d) OVER w,AVG(r) OVER w,AVG(d) OVER w FROM t WINDOW w AS (ORDER BY id ROWS 2 PRECEDING)",
            "SELECT id,SUM(r) OVER w,SUM(d) OVER w,AVG(r) OVER w,AVG(d) OVER w FROM t WINDOW w AS (ORDER BY id RANGE 2 PRECEDING)",
        })
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
            result.Columns.Skip(1).Select(column => column.Type).ShouldBe(
                [DatabaseType.Float32, DatabaseType.Float64, DatabaseType.Float64, DatabaseType.Float64]);
            var rows = await Rows(result);
            bool window = sql.Contains("WINDOW");
            rows.Length.ShouldBe(window ? groups * 3 : groups);
            var spill = SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull();
            if (window) { spill.Runs.ShouldBeGreaterThan(0); }
            else { spill.Batches.ShouldBeGreaterThan(0); }
            int checkedGroups = 0;
            foreach (var row in rows)
            {
                int id = (int)row.Cells[0]!;
                if (window && id % 3 != 2) { continue; }
                int group = window ? id / 3 : id;
                row.Cells[1..].ShouldBe(expected[group % expected.Length]);
                checkedGroups++;
            }
            checkedGroups.ShouldBe(groups);
        }
        // The window input is in increasing id order. Its first triple sums to
        // zero in that order, but the aggregate's own ordering gives one.
        await using (var result = (DatabaseResultSet)await session.ExecuteAsync("""
            SELECT SUM(r ORDER BY id DESC) FILTER (WHERE g=0) OVER w,
                   AVG(d ORDER BY id DESC) FILTER (WHERE g=0) OVER w
            FROM t WINDOW w AS (ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING)
            """))
        {
            var rows = await Rows(result);
            rows.Length.ShouldBe(groups * 3);
            rows[0].Cells.ShouldBe([1f, 1d / 3]);
            rows[^1].Cells.ShouldBe(rows[0].Cells);
            SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().Runs.ShouldBeGreaterThan(0);
        }

        // The overflowing group arrives after the partition writer has taken over.
        await session.ExecuteAsync($"INSERT INTO t VALUES(6300,{groups},CAST('3e38' AS REAL),NULL),(6301,{groups},CAST('3e38' AS REAL),NULL)");
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("SELECT g,SUM(r) FROM t GROUP BY g"));
        failure.Diagnostics[0].Code.ShouldBe("CS02002");
        SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().Batches.ShouldBeGreaterThan(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
    }
}
