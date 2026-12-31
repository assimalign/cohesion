using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlWindowPositionTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Generated windows agree with row evaluation in encounter order")]
    [InlineData(false, 71, 1169)]
    [InlineData(true, 480, 2173)]
    public async Task Execute_GeneratedFrames_ShouldMatchRowsAsync(bool files, int count, int seed)
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(files, files ? 262144 : 1 << 24);
        await query.SeedAsync(count);
        var random = new Random(seed);
        string[] calls =
        [
            "ROW_NUMBER()", "RANK()", "DENSE_RANK()", "NTILE(3)", "PERCENT_RANK()", "CUME_DIST()",
            "LAG(v,id%5-2,-1)", "LEAD(v,2,0)", "FIRST_VALUE(v)", "LAST_VALUE(v)", "NTH_VALUE(v,id%3+1)",
            "COUNT(*)", "SUM(v)", "AVG(v)", "MIN(v)", "MAX(v)", "BOOL_AND(v>0)", "BOOL_OR(k=2)",
            "STDDEV_POP(v)", "VAR_SAMP(v)", "SUM(v+1) FILTER(WHERE k<>1)", "COUNT(v) FILTER(WHERE p>0)",
        ];
        string[] modes = ["ROWS", "GROUPS", "RANGE"];
        string[] exclude = ["NO OTHERS", "TIES", "GROUP", "CURRENT ROW"];
        int spools = 0;
        for (int i = 0; i < calls.Length * 2; i++)
        {
            int index = i % calls.Length;
            string ignore = index is >= 6 and <= 10 && i >= calls.Length ? " IGNORE NULLS" : "";
            string order = (random.Next(2) == 0 ? "ASC" : "DESC") + (random.Next(2) == 0 ? " NULLS FIRST" : " NULLS LAST");
            string frame = $"{modes[i % 3]} BETWEEN {random.Next(5)} PRECEDING AND {random.Next(4)} FOLLOWING EXCLUDE {exclude[i % 4]}";
            string sql = $"SELECT id,LENGTH(pad),{calls[index]}{ignore} OVER(PARTITION BY p ORDER BY k {order} {frame}) FROM t";

            // Act
            var expected = await query.RunAsync(sql, force: true);
            var actual = await query.RunAsync(sql);

            // Assert
            expected.Error.ShouldBeNull(sql);
            actual.ShouldMatch(expected, sql);
            query.Phases.ShouldContain("positions", sql);
            if (query.Phases.Contains("read")) { spools++; }
        }
        spools.ShouldBe(files ? calls.Length * 2 : 0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Shared and independent orders preserve ties, grouped slots and shared readers")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_MultipleOrders_ShouldMatchRowsAsync(bool files)
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(files);
        await query.SeedAsync(119);
        await query.ExecuteAsync("CREATE VIEW vals AS SELECT id,k FROM t");
        string[] statements =
        [
            "SELECT id,ROW_NUMBER() OVER(ORDER BY k,id DESC),LAG(v) OVER(ORDER BY k),RANK() OVER(ORDER BY p) FROM t",
            "SELECT id,ROW_NUMBER() OVER(ORDER BY k,id DESC),ROW_NUMBER() OVER(ORDER BY k) FROM t GROUP BY id,k",
            "SELECT p,k,SUM(v),LAG(SUM(v)) OVER(ORDER BY k,p DESC),RANK() OVER(ORDER BY k) FROM t GROUP BY p,k",
            "SELECT t.id,LAG(t.id) OVER(PARTITION BY u.k ORDER BY t.v) FROM t JOIN vals u ON t.id=u.id",
            "SELECT DISTINCT p,RANK() OVER(ORDER BY k) AS n FROM t ORDER BY n DESC,p LIMIT 17 OFFSET 2",
            "SELECT id,SUM(v) OVER(ORDER BY k,id),SUM(v) OVER(ORDER BY k RANGE 1 PRECEDING) FROM t",
            "SELECT id,DENSE_RANK() OVER(PARTITION BY pad ORDER BY k),COUNT(*) OVER(ORDER BY pad) FROM t",
            "WITH x AS (SELECT id,k FROM t),w AS (SELECT id,ROW_NUMBER() OVER(ORDER BY k) AS n FROM x) " +
                "SELECT x.id,w.n FROM x JOIN w ON x.id=w.id",
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<33) SELECT n,RANK() OVER(ORDER BY n) FROM r",
        ];
        foreach (string sql in statements)
        {
            // Act
            var expected = await query.RunAsync(sql, force: true);
            var actual = await query.RunAsync(sql);

            // Assert
            expected.Error.ShouldBeNull(sql);
            actual.ShouldMatch(expected, sql);
            query.Phases.ShouldContain("positions", sql);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Static key types retain comparison order and peer identity")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_TypedKeys_ShouldMatchRowsAsync(bool files)
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(files);
        await query.SeedAsync(files ? 480 : 73);
        string[] keys =
        [
            "k", "CAST(k AS SMALLINT)", "CAST(k AS BIGINT)", "CAST(k AS DECIMAL(9,3))", "k>2",
            "CAST(CASE WHEN k=1 THEN '-0' WHEN k=2 THEN 'NaN' ELSE '0' END AS DOUBLE)",
            "CAST(CASE WHEN k=2 THEN '2001-01-01' ELSE '1999-01-01' END AS DATE)",
            "CAST(CASE WHEN k=2 THEN '2001-01-01 01:02:03' ELSE '1999-01-01 01:02:04' END AS TIMESTAMP)",
            "CAST(CASE WHEN k=2 THEN '00112233-4455-6677-8899-aabbccddeeff' ELSE 'f0112233-4455-6677-8899-aabbccddeeff' END AS UUID)",
            "CASE WHEN k=1 THEN X'001000' ELSE X'0010FF' END",
            "CAST(LEFT(pad,45)||CAST(k AS TEXT) AS VARCHAR(50))", "CAST(LEFT(pad,45)||CAST(k AS TEXT) AS CHAR(50)) COLLATE case_insensitive",
        ];
        foreach (string key in keys)
        {
            string sql = $"SELECT id,LENGTH(pad),ROW_NUMBER() OVER w,DENSE_RANK() OVER w FROM t " +
                $"WINDOW w AS (PARTITION BY p ORDER BY {key} DESC NULLS FIRST)";

            // Act
            var expected = await query.RunAsync(sql, force: true);
            var actual = await query.RunAsync(sql);

            // Assert
            expected.Error.ShouldBeNull(sql);
            actual.ShouldMatch(expected, sql);
            query.Phases.ShouldContain("positions", sql);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Positional eligibility covers the twelve benchmark windows and excludes sensitive expressions")]
    public async Task Execute_BenchmarkAndSensitiveInputs_ShouldChooseExpectedPathAsync()
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(true);
        await query.SeedAsync(60);
        await query.ExecuteAsync("CREATE SEQUENCE s");
        await query.ExecuteAsync("CREATE FUNCTION observed(i INT) RETURNS INT VOLATILE RETURN i");
        string[] windows =
        [
            "ROW_NUMBER() OVER(ORDER BY k)", "ROW_NUMBER() OVER(ORDER BY pad)",
            "ROW_NUMBER() OVER(PARTITION BY p ORDER BY k)", "RANK() OVER(ORDER BY k)",
            "RANK() OVER(PARTITION BY p ORDER BY k)", "LAG(k) OVER(ORDER BY id)",
            "LAG(k) OVER(PARTITION BY p ORDER BY id)", "SUM(k) OVER(ORDER BY id)",
            "SUM(k) OVER(PARTITION BY p ORDER BY id)", "SUM(k) OVER(PARTITION BY p)", "COUNT(*) OVER()",
            "ROW_NUMBER() OVER(PARTITION BY p ORDER BY k)",
            "LAG(observed(k)) OVER()", "LAG((SELECT 1)) OVER()", "STRING_AGG(pad,',') OVER()",
            "LAG(nextval('s')) OVER()", "ARRAY_AGG(id) OVER()", "SUM(CAST(k AS DOUBLE)) OVER()",
        ];
        for (int i = 0; i < windows.Length; i++)
        {
            string sql = i < 11 ? $"SELECT SUM(n) FROM (SELECT {windows[i]} AS n FROM t) w" : $"SELECT id,{windows[i]} FROM t";

            // Act
            var answer = await query.RunAsync(sql);

            // Assert
            answer.Error.ShouldBeNull(sql);
            query.Phases.ShouldContain(i < 12 ? "positions" : "rows", sql);
            query.Phases.ShouldNotContain("retry", sql);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Analyzed work agrees for shared sorts, moving intervals and exclusions")]
    [InlineData("RANGE BETWEEN 1 PRECEDING AND 2 FOLLOWING EXCLUDE TIES")]
    [InlineData("ROWS BETWEEN 3 PRECEDING AND 4 FOLLOWING EXCLUDE CURRENT ROW")]
    [InlineData("GROUPS BETWEEN 2 PRECEDING AND 1 FOLLOWING EXCLUDE GROUP")]
    public async Task Execute_AnalyzedFrames_ShouldCountTheSameWorkAsync(string frame)
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(false);
        await query.SeedAsync(104);
        string sql = $"EXPLAIN ANALYZE SELECT SUM(v) OVER(PARTITION BY p ORDER BY k {frame})," +
            "ROW_NUMBER() OVER(PARTITION BY p ORDER BY k,id),COUNT(*) OVER(PARTITION BY p) FROM t";

        // Act
        var expected = await query.RunAsync(sql, force: true);
        long visits = query.Metrics.WindowFrameWorkVisits;
        var actual = await query.RunAsync(sql);

        // Assert
        expected.Error.ShouldBeNull();
        actual.Error.ShouldBeNull();
        query.Phases.ShouldContain("positions");
        query.Metrics.WindowFrameWorkVisits.ShouldBe(visits);
        var details = expected.Rows.Where(r => Equals(r[2], "WindowAgg")).Select(r => r[5]).ToArray();
        details.Length.ShouldBe(3);
        actual.Rows.Where(r => Equals(r[2], "WindowAgg")).Select(r => r[5]).ToArray().ShouldBe(details);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Several groups share one forward input pass and one result pass")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_ThreeGroups_ShouldReadOneInputAsync(bool files)
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(files, files ? 262144 : 1 << 24);
        await query.SeedAsync(480);
        const string sql = "SELECT id,LENGTH(pad),ROW_NUMBER() OVER(PARTITION BY p ORDER BY k,id DESC)," +
            "SUM(v) OVER(PARTITION BY p ORDER BY k RANGE 1 PRECEDING)," +
            "LEAD(k) IGNORE NULLS OVER(PARTITION BY p ORDER BY v) FROM t";

        // Act
        var expected = await query.RunAsync(sql, force: true);
        var actual = await query.RunAsync(sql);

        // Assert
        expected.Error.ShouldBeNull();
        actual.ShouldMatch(expected, sql);
        query.Phases.ShouldContain("positions");
        query.Phases.Count(p => p == "read").ShouldBe(files ? 2 : 0);
        query.Phases.Count(p => p == "sort").ShouldBe(2);
    }
}
