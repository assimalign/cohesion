using System;
using System.Globalization;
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
    [Theory(DisplayName = "Cohesion Test [Sql] - Grouped ranks use one window sort for 4,000 groups (#1822)")]
    [InlineData(67108864, false)]
    [InlineData(262144, true)]
    public async Task ExecuteAsync_GroupedRanks_ShouldSortOnce(int grant, bool spill)
    {
        // Arrange
        const string sql = "SELECT RANK() OVER (ORDER BY p), DENSE_RANK() OVER (ORDER BY p) FROM t GROUP BY p";
        await using var engine = await CreateWindowAsync("grouped-ranks", grant);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await SeedWindowGroupsAsync(session);
        int sorts = 0;
        long charged = 0;
        SqlRowCollector.ObserveSpill = phase => { if (phase == "window-keys") { sorts++; } };
        SqlStatementMetrics.AfterMemoryReservation = (_, bytes) => charged += bytes;

        // Act
        RowValues[] rows;
        try
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
            rows = await Rows(result);
        }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; SqlRowCollector.ObserveSpill = null; }
        var metrics = session.LastStatementMetrics!;
        var windows = await ExplainWindowsAsync(session, sql);

        // Assert. An identical specification has one owner. Only a separate prefix stage reports sharing.
        windows.ShouldHaveSingleItem().ShouldContain("functions=RANK, DENSE_RANK; sort_shared=false; sort_count=1", Case.Sensitive);
        sorts.ShouldBe(spill ? 1 : 0);
        rows.Length.ShouldBe(4000);
        for (int i = 0; i < rows.Length; i++)
        {
            long rank = (i * 73) % 4000 + 1;
            rows[i].Cells.ShouldBe(new object?[] { rank, rank });
        }
        // Two independent sorts charged these totals before #1822.
        charged.ShouldBeLessThan(spill ? 36836187L : 5643384L);
        metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(spill ? grant : 3421472L);
        if (spill) { SqlHashSpillMetrics.For(metrics).ShouldNotBeNull().PeakBytes.ShouldBeLessThan(565248L); }
        metrics.HashMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Grouped window sort sharing preserves independent results in memory and on disk (#1822)")]
    public async Task ExecuteAsync_GroupedWindowCorpus_ShouldMatchIndependentSorts()
    {
        // Arrange. The CASE wraps one key in the reference query to force independent sorts.
        // Grouping sets must fit before the window can spill. A wide LAG result fills the window grant.
        const string wide = ", LENGTH(LAG(CAST(CAST(p AS TEXT) AS CHAR(1200))) OVER (ORDER BY p))";
        (string Key, string Template, int Sorts)[] corpus =
        [
            ("t.p", "SELECT p,RANK() OVER (ORDER BY p),DENSE_RANK() OVER (ORDER BY {0} ASC NULLS FIRST) FROM t GROUP BY p", 1),
            ("p", "SELECT p,RANK() OVER w,DENSE_RANK() OVER (ORDER BY {0}) FROM t GROUP BY p WINDOW w AS (ORDER BY p)", 1),
            ("p", "SELECT p,RANK() OVER (ORDER BY p),DENSE_RANK() OVER (ORDER BY {0} DESC) FROM t GROUP BY p", 2),
            ("k", "SELECT p,k,RANK() OVER (ORDER BY k NULLS FIRST),DENSE_RANK() OVER (ORDER BY {0} NULLS LAST) FROM t GROUP BY p,k", 2),
            ("note", "SELECT p,note,RANK() OVER (ORDER BY note COLLATE binary),DENSE_RANK() OVER (ORDER BY {0} COLLATE case_insensitive) FROM t GROUP BY p,note", 2),
            ("note", "SELECT p,note,RANK() OVER (ORDER BY note COLLATE case_insensitive),DENSE_RANK() OVER (ORDER BY {0} COLLATE case_insensitive) FROM t GROUP BY p,note", 1),
            ("p+0", "SELECT p,RANK() OVER (ORDER BY p),DENSE_RANK() OVER (ORDER BY {0}) FROM t GROUP BY p", 2),
            ("k", "SELECT p,k,RANK() OVER (ORDER BY {0}),ROW_NUMBER() OVER (ORDER BY k,p) FROM t GROUP BY p,k", 1),
            ("k", "SELECT p,k,ROW_NUMBER() OVER (ORDER BY {0}),ROW_NUMBER() OVER (ORDER BY k,p) FROM t GROUP BY p,k", 1),
            ("k", "SELECT p,k,SUM(p) OVER (ORDER BY {0} ROWS 1 PRECEDING),ROW_NUMBER() OVER (ORDER BY k,p) FROM t GROUP BY p,k", 1),
            ("k", "SELECT p,k,LAG(p) OVER (ORDER BY k),SUM(p) OVER (ORDER BY {0} ROWS 1 PRECEDING) FROM t GROUP BY p,k", 1),
            ("k", "SELECT p,k,RANK() OVER (PARTITION BY k ORDER BY p),DENSE_RANK() OVER (PARTITION BY {0} ORDER BY p) FROM t GROUP BY p,k", 1),
            ("v", "SELECT p,k,RANK() OVER (PARTITION BY k ORDER BY {0}),ROW_NUMBER() OVER (PARTITION BY k ORDER BY v,p) FROM t GROUP BY p,k,v", 1),
            ("k", "SELECT p,k,RANK() OVER (PARTITION BY k ORDER BY p),DENSE_RANK() OVER (ORDER BY {0},p) FROM t GROUP BY p,k", 2),
            ("SUM(v)", "SELECT p,RANK() OVER (ORDER BY SUM(v)),DENSE_RANK() OVER (ORDER BY {0}) FROM t GROUP BY p", 1),
            ("SUM(v)", "SELECT p,RANK() OVER (ORDER BY {0}),ROW_NUMBER() OVER (ORDER BY SUM(v),p) FROM t GROUP BY p", 1),
            ("SUM(k)", "SELECT p,RANK() OVER (ORDER BY SUM(v)),DENSE_RANK() OVER (ORDER BY {0}) FROM t GROUP BY p", 2),
            ("p+1", "SELECT p+1,RANK() OVER (ORDER BY p+1),DENSE_RANK() OVER (ORDER BY {0}) FROM t GROUP BY p+1", 1),
            ("p", "SELECT p,k,GROUPING(p,k),RANK() OVER (ORDER BY p),DENSE_RANK() OVER (ORDER BY {0})" + wide + " FROM t WHERE p<90 GROUP BY GROUPING SETS ((p,k),(p),())", 1),
            ("p", "SELECT p,GROUPING(p),RANK() OVER (ORDER BY p),DENSE_RANK() OVER (ORDER BY {0})" + wide + " FROM t WHERE p<115 GROUP BY ROLLUP(p)", 1),
            ("p", "SELECT p,k,GROUPING(p,k),RANK() OVER (ORDER BY p),DENSE_RANK() OVER (ORDER BY {0})" + wide + " FROM t WHERE p<90 GROUP BY CUBE(p,k)", 1),
            ("GROUPING(p)", "SELECT p,GROUPING(p),RANK() OVER (ORDER BY GROUPING(p)),DENSE_RANK() OVER (ORDER BY {0})" + wide + " FROM t WHERE p<115 GROUP BY ROLLUP(p)", 2),
            ("GROUPING(k)", "SELECT p,k,RANK() OVER (ORDER BY GROUPING(p)),DENSE_RANK() OVER (ORDER BY {0})" + wide + " FROM t WHERE p<90 GROUP BY CUBE(p,k)", 3),
            ("p", "SELECT p,RANK() OVER (ORDER BY p),DENSE_RANK() OVER (ORDER BY {0}) FROM t GROUP BY p HAVING SUM(v)>2", 1),
            ("k", "SELECT DISTINCT RANK() OVER (ORDER BY k),DENSE_RANK() OVER (ORDER BY {0}) FROM t GROUP BY p,k", 1),
            ("p", "SELECT p,RANK() OVER (ORDER BY p),DENSE_RANK() OVER (ORDER BY {0}) FROM t GROUP BY p ORDER BY p DESC LIMIT 17 OFFSET 3", 1),
            ("p", "SELECT p,LAG(nextval('s')) OVER (ORDER BY p),LAG(nextval('s')) OVER (ORDER BY {0}) FROM t GROUP BY p", 1),
            ("p", "SELECT p,LAG(nextval('s')) OVER (ORDER BY p),LAG(nextval('s')) OVER (ORDER BY k),LAG(nextval('s')) OVER (ORDER BY {0}) FROM t GROUP BY p,k", 3),
        ];
        await using var fitting = await CreateWindowAsync("groups-fit", 67108864);
        await using var spilled = await CreateWindowAsync("groups-spill", 262144);
        await using var a = await (await fitting.CreateDatabaseAsync("db")).CreateSessionAsync();
        a.Database.Catalog.ForceRowWindowsForTest = true;
        await using var b = await (await spilled.CreateDatabaseAsync("db")).CreateSessionAsync();
        b.Database.Catalog.ForceRowWindowsForTest = true;
        await SeedWindowGroupsAsync(a);
        await SeedWindowGroupsAsync(b);
        await a.ExecuteAsync("CREATE SEQUENCE reference_seq");

        foreach (var (key, template, expectedSorts) in corpus)
        {
            string sql = string.Format(CultureInfo.InvariantCulture, template, key);
            string reference = string.Format(CultureInfo.InvariantCulture, template, $"CASE WHEN TRUE THEN {key} END")
                .Replace("nextval('s')", "nextval('reference_seq')", StringComparison.Ordinal);
            await using var independent = (DatabaseResultSet)await a.ExecuteAsync(reference);
            var expected = await Rows(independent);
            int sorts = 0;
            SqlRowCollector.ObserveSpill = phase => { if (phase == "window-keys") { sorts++; } };
            try
            {
                // Act
                await using var left = (DatabaseResultSet)await a.ExecuteAsync(sql);
                var memoryRows = await Rows(left);
                sorts.ShouldBe(0, sql);
                await using var right = (DatabaseResultSet)await b.ExecuteAsync(sql);
                var diskRows = await Rows(right);

                // Assert
                sorts.ShouldBe(expectedSorts, sql);
                memoryRows.ShouldBe(expected, customMessage: sql);
                diskRows.ShouldBe(expected, customMessage: sql);
                b.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            }
            finally { SqlRowCollector.ObserveSpill = null; }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Same-named columns in different group slots have independent ranks (#1822)")]
    public async Task ExecuteAsync_DifferentGroupPositions_ShouldSortSeparately()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("grouped-positions", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(p INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES (2),(1)");
        const string sql = "SELECT x.p,y.p,RANK() OVER (ORDER BY x.p),DENSE_RANK() OVER (ORDER BY y.p) " +
            "FROM t x CROSS JOIN t y GROUP BY x.p,y.p ORDER BY x.p,y.p";

        // Act
        var windows = await ExplainWindowsAsync(session, sql);
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var rows = await Rows(result);

        // Assert
        windows.Length.ShouldBe(2);
        windows.ShouldAllBe(detail => detail.Contains("sort_shared=false; sort_count=1", StringComparison.Ordinal));
        rows[1].Cells.ShouldBe(new object?[] { 1, 2, 1L, 2L });
        rows[2].Cells.ShouldBe(new object?[] { 2, 1, 3L, 1L });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Grouped window collations retain distinct peer boundaries (#1822)")]
    public async Task ExecuteAsync_DifferentGroupCollations_ShouldKeepDistinctPeers()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("grouped-collations", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(p TEXT COLLATE binary)");
        await session.ExecuteAsync("INSERT INTO t VALUES ('a'),('A'),('b')");
        const string sql = "SELECT p,RANK() OVER (ORDER BY p COLLATE binary),DENSE_RANK() OVER (ORDER BY p COLLATE case_insensitive) " +
            "FROM t GROUP BY p ORDER BY p";

        // Act
        var windows = await ExplainWindowsAsync(session, sql);
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var rows = await Rows(result);

        // Assert
        windows.Length.ShouldBe(2);
        rows[1].Cells.ShouldBe(new object?[] { "a", 2L, 1L });
        rows[2].Cells.ShouldBe(new object?[] { "b", 3L, 2L });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Volatile window keys retain independent calls and sorts (#1763, #1822)")]
    [InlineData("ORDER BY stamp(p)", " GROUP BY p")]
    [InlineData("ORDER BY ABS(stamp(p))", " GROUP BY p")]
    [InlineData("PARTITION BY stamp(p) ORDER BY p", " GROUP BY p")]
    [InlineData("ORDER BY stamp(p)", " GROUP BY ROLLUP(p)")]
    [InlineData("ORDER BY stamp(p)", "")]
    public async Task ExecuteAsync_VolatileWindowKeys_ShouldEvaluateEachOccurrence(string key, string grouping)
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("volatile-grouped-keys");
        builder.Functions.Add(SqlScalarFunction.Create<int, int>("stamp", p => ++calls <= 3 ? p : -p));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(p INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES (1),(2),(3)");

        // Act
        var windows = await ExplainWindowsAsync(session, $"SELECT RANK() OVER ({key}),DENSE_RANK() OVER ({key}) FROM t{grouping}");

        // Assert
        calls.ShouldBe(6);
        windows.Length.ShouldBe(2);
        windows.ShouldAllBe(detail => detail.Contains("sort_shared=false; sort_count=1", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Named volatile window keys retain their evaluation counts (#1789, #1822)")]
    [InlineData("", "w", 1)]
    [InlineData("", "other_window", 2)]
    [InlineData(" GROUP BY p", "w", 2)]
    [InlineData(" GROUP BY p", "other_window", 2)]
    public async Task ExecuteAsync_NamedVolatileKeys_ShouldPreserveCalls(string grouping, string second, int sorts)
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("named-volatile-keys");
        builder.Functions.Add(SqlScalarFunction.Create<int, int>("stamp", p => { calls++; return p; }));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(p INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES (1),(2),(3)");

        // Act
        var windows = await ExplainWindowsAsync(session,
            $"SELECT RANK() OVER w,DENSE_RANK() OVER {second} FROM t{grouping} " +
            "WINDOW w AS (ORDER BY stamp(p)), other_window AS (ORDER BY stamp(p))");

        // Assert
        calls.ShouldBe(3 * sorts);
        windows.Length.ShouldBe(sorts);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A grouped prefix cannot consume an ordering with a volatile suffix (#1822)")]
    public async Task ExecuteAsync_VolatileOrderSuffix_ShouldSortSeparately()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("volatile-prefix", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(p INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES (1),(2)");
        await session.ExecuteAsync("CREATE SEQUENCE s");

        // Act
        var windows = await ExplainWindowsAsync(session,
            "SELECT RANK() OVER (ORDER BY p),ROW_NUMBER() OVER (ORDER BY p,nextval('s')) FROM t GROUP BY p");

        // Assert
        windows.Length.ShouldBe(2);
        windows.ShouldAllBe(detail => detail.Contains("sort_shared=false; sort_count=1", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Grouped window prefixes report the reused ordering (#1822)")]
    public async Task ExecuteAsync_GroupedPrefix_ShouldExplainSharedSort()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("grouped-prefix", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(p INT,k INT,v INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES (1,2,3),(1,2,1),(1,3,2)");
        const string sql = "SELECT RANK() OVER (PARTITION BY p ORDER BY k),ROW_NUMBER() OVER (PARTITION BY p ORDER BY k,v) " +
            "FROM t GROUP BY p,k,v";

        // Act
        var windows = await ExplainWindowsAsync(session, sql);

        // Assert
        windows.Length.ShouldBe(2);
        windows[0].ShouldContain("functions=RANK; sort_shared=true; sort_count=0", Case.Sensitive);
        windows[1].ShouldContain("functions=ROW_NUMBER; sort_shared=false; sort_count=1", Case.Sensitive);
    }

    private static async Task<string[]> ExplainWindowsAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("EXPLAIN ANALYZE " + sql);
        return (await Rows(result)).Where(row => Equals(row.Cells[2], "WindowAgg")).Select(row => (string)row.Cells[5]!).ToArray();
    }

    private static async Task SeedWindowGroupsAsync(SqlDatabaseSession session)
    {
        await session.ExecuteAsync("CREATE TABLE t(p INT,k INT,v INT,note TEXT COLLATE binary)");
        await session.ExecuteAsync("CREATE SEQUENCE s");
        for (int first = 0; first < 4000; first += 200)
        {
            var values = Enumerable.Range(first, 200).Select(i =>
            {
                int p = i * 73 % 4000; // Encounter order differs from the secondary ORDER BY within each peer set.
                string k = p % 13 == 0 ? "NULL" : (p % 7).ToString(CultureInfo.InvariantCulture);
                return $"({p},{k},{p % 23},'{(p % 4) switch { 0 => "A", 1 => "a", 2 => "b", _ => "B" }}')";
            });
            await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', values));
        }
    }
}
