using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlWindowFrameTests
{
    private const string groupedInput = "CREATE TABLE t(p INT,v INT); INSERT INTO t VALUES (1,2),(1,3),(2,7);";

    [Theory(DisplayName = "Cohesion Test [Sql] - Window keys use the grouping mask of each completed group")]
    [InlineData("p", false)]
    [InlineData("ROLLUP(p)", true)]
    [InlineData("CUBE(p)", true)]
    [InlineData("GROUPING SETS ((p),())", true)]
    public async Task Execute_GroupingWindowKeys_ShouldCountPeersAndPartitionsAsync(string grouping, bool subtotal)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("window-keys", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, groupedInput);

        // Act and assert each key in isolation. Projecting a separate GROUPING call would force mask binding.
        await CheckAsync("(ORDER BY GROUPING(p))", "", 3L);
        await CheckAsync("(PARTITION BY GROUPING(p))", "", 1L);
        await CheckAsync("w", "WINDOW w AS (ORDER BY GROUPING(p))", 3L);
        await CheckAsync("w", "WINDOW w AS (PARTITION BY GROUPING(p))", 1L);
        await CheckAsync("(w ORDER BY GROUPING(p))", "WINDOW w AS ()", 3L);
        await CheckAsync("w", "WINDOW base AS (PARTITION BY GROUPING(p)), w AS (base ORDER BY p)", 1L, 1L);
        await CheckAsync("(PARTITION BY CASE WHEN GROUPING(p)=0 THEN 0 ELSE p END)", "", 1L);

        async Task CheckAsync(string over, string definitions, long subtotalCount, long firstCount = 2L)
        {
            string sql = $"SELECT p,COUNT(*) OVER {over} FROM t GROUP BY {grouping} {definitions} ORDER BY p NULLS LAST";
            var rows = await RowsAsync(session, sql);
            rows.Count.ShouldBe(subtotal ? 3 : 2, sql);
            rows[0].ShouldBe([1, firstCount], sql);
            rows[1].ShouldBe([2, 2L], sql);
            if (subtotal) { rows[2].ShouldBe([null, subtotalCount], sql); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Window frame offsets refuse GROUPING before binding its arguments")]
    [InlineData("p")]
    [InlineData("ROLLUP(p)")]
    [InlineData("CUBE(p)")]
    [InlineData("GROUPING SETS ((p),())")]
    public async Task Execute_GroupingWindowOffsets_ShouldRefuseGroupingAsync(string grouping)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("window-offsets", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, groupedInput);

        // Act and assert
        foreach (string keys in new[] { "ORDER BY p", "ORDER BY GROUPING(p)", "PARTITION BY GROUPING(p) ORDER BY p" })
        {
            await RefuseAsync(session,
                $"SELECT COUNT(*) OVER ({keys} ROWS GROUPING(p) PRECEDING) FROM t GROUP BY {grouping}", "CS05081");
            await RefuseAsync(session, $"SELECT COUNT(*) OVER w FROM t GROUP BY {grouping} " +
                $"WINDOW w AS ({keys} ROWS BETWEEN CURRENT ROW AND (1+GROUPING_ID(p)) FOLLOWING)", "CS05081");
        }
        await RefuseAsync(session, $"SELECT COUNT(*) OVER (ROWS GROUPING(v) PRECEDING) FROM t GROUP BY {grouping}", "CS05081");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Window FILTER refuses grouping and aggregates throughout the predicate")]
    [InlineData("GROUPING(p)=0", "CS05074")]
    [InlineData("CASE WHEN GROUPING(p)=0 THEN TRUE ELSE FALSE END", "CS05074")]
    [InlineData("ABS(GROUPING(p))=0", "CS05074")]
    [InlineData("COALESCE(GROUPING_ID(p),1)=0", "CS05074")]
    [InlineData("CAST(GROUPING(p) AS BIGINT)=0", "CS05074")]
    [InlineData("FALSE OR (p>0 AND GROUPING(p)=0)", "CS05074")]
    [InlineData("SUM(v)>1", "CS05073")]
    [InlineData("CASE WHEN SUM(v)>1 THEN TRUE ELSE FALSE END", "CS05073")]
    [InlineData("ABS(SUM(v))>1", "CS05073")]
    [InlineData("COALESCE(SUM(v),0)>1", "CS05073")]
    [InlineData("CAST(SUM(v) AS BIGINT)>1", "CS05073")]
    [InlineData("FALSE OR (p>0 AND SUM(v)>1)", "CS05073")]
    [InlineData("(SELECT GROUPING(t.p))=0", "CS05074")]
    [InlineData("(SELECT SUM(t.v))>1", "CS05073")]
    [InlineData("(SELECT (SELECT GROUPING(t.p)) FROM t i LIMIT 1)=0", "CS05074")]
    [InlineData("(SELECT (SELECT SUM(t.v)) FROM t i LIMIT 1)>1", "CS05073")]
    public async Task Execute_GroupingWindowFilter_ShouldRejectSameLevelCallsAsync(string condition, string code)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("window-filter", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, groupedInput);
        string aggregate = code == "CS05074" ? "COUNT(*)" : "SUM(SUM(v))";

        string select = $"SELECT {aggregate} FILTER (WHERE {condition}) OVER ";

        // Act and assert
        foreach (string grouping in new[] { "p", "ROLLUP(p)", "CUBE(p)", "GROUPING SETS ((p),())" })
        {
            await RefuseAsync(session, $"{select}() FROM t GROUP BY {grouping}", code);
            await RefuseAsync(session, $"{select}w FROM t GROUP BY {grouping} WINDOW w AS (ORDER BY p)", code);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - HAVING can request a mask without admitting it or an aggregate in window FILTER")]
    [InlineData("GROUPING(p)=0", "CS05074")]
    [InlineData("SUM(v)>1", "CS05073")]
    public async Task Execute_GroupingWindowHaving_ShouldRefuseFilterDuringPlanningAsync(string condition, string code)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("window-having", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, groupedInput);

        // Act and assert
        await RefuseAsync(session,
            $"EXPLAIN SELECT COUNT(*) FILTER (WHERE {condition}) OVER () FROM t GROUP BY p HAVING GROUPING(p)=0", code);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Window FILTER allows child-owned calls and aggregate arguments")]
    [InlineData("p", false)]
    [InlineData("ROLLUP(p)", true)]
    [InlineData("CUBE(p)", true)]
    [InlineData("GROUPING SETS ((p),())", true)]
    public async Task Execute_GroupingWindowSubqueries_ShouldRespectQueryLevelsAsync(string grouping, bool subtotal)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("window-subqueries", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, groupedInput);

        // Act
        var rows = await RowsAsync(session,
            "SELECT p,SUM(SUM(v)) OVER w,COUNT(*) FILTER (WHERE (SELECT SUM(i.v) FROM t i WHERE i.p=t.p)>5) OVER w," +
            "COUNT(*) FILTER (WHERE (SELECT GROUPING(i.p) FROM t i GROUP BY i.p LIMIT 1)=0) OVER ()," +
            $"SUM(v) FILTER (WHERE v>2) FROM t GROUP BY {grouping} WINDOW w AS () ORDER BY p NULLS LAST");

        // Assert
        long count = subtotal ? 3L : 2L;
        decimal total = subtotal ? 24m : 12m;
        rows.Count.ShouldBe((int)count);
        rows[0].ShouldBe([1, total, 1L, count, 3m]);
        rows[1].ShouldBe([2, total, 1L, count, 7m]);
        if (subtotal) { rows[2].ShouldBe([null, total, 1L, count, 10m]); }
        await RefuseAsync(session, $"SELECT COUNT(*) FILTER (WHERE SUM(v)>1) FROM t GROUP BY {grouping}", "CS05073");
        await RefuseAsync(session, $"SELECT COUNT(*) FILTER (WHERE GROUPING(p)=0) FROM t GROUP BY {grouping}", "CS05074");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A view with a grouping window key binds after reopen")]
    public async Task Open_GroupingWindowView_ShouldReloadKeysAsync()
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "cohesion-window-grouping-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var engine = SqlDatabaseEngine.Create("window-view", new() { RootPath = root }))
            {
                var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
                await using var session = await db.CreateSessionAsync(CancellationToken.None);
                await ExecuteAsync(session, groupedInput);
                await ExecuteAsync(session, "CREATE VIEW counts AS SELECT p,COUNT(*) OVER (ORDER BY GROUPING(p)) AS n FROM t GROUP BY p");
            }

            // Act
            await using var reopened = SqlDatabaseEngine.Create("window-view", new() { RootPath = root });
            var next = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
            await using var reader = await next.CreateSessionAsync(CancellationToken.None);
            var rows = await RowsAsync(reader, "SELECT p,n FROM counts ORDER BY p");

            // Assert
            rows.Count.ShouldBe(2);
            rows[0].ShouldBe([1, 2L]);
            rows[1].ShouldBe([2, 2L]);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    private static async Task RefuseAsync(SqlDatabaseSession session, string sql, string code)
    {
        var error = await Should.ThrowAsync<DatabaseException>(async () => await ExecuteAsync(session, sql), sql);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code, sql);
    }
}
