using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSpatialNearestTests
{
    private const string chosen = "spatial-nearest:near";

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should serve every spelling of the distance order")]
    [InlineData("SELECT id FROM t ORDER BY g <-> geometry 'POINT(50 50)' LIMIT 3")]
    [InlineData("SELECT id FROM t ORDER BY geometry 'POINT(50 50)' <-> g ASC NULLS LAST LIMIT 3")]
    [InlineData("SELECT id FROM t ORDER BY ST_Distance(g, ST_Point(50, 50)) LIMIT 3")]
    [InlineData("SELECT id, g <-> ST_Point(50, 50) AS d FROM t ORDER BY d LIMIT 3")]
    [InlineData("SELECT id, g <-> ST_Point(50, 50) FROM t ORDER BY 2 LIMIT 3")]
    [InlineData("SELECT x.id FROM t AS x WHERE x.kind >= 0 ORDER BY x.g <-> ST_Point(50, 50) LIMIT 2 OFFSET 0")]
    [InlineData("SELECT s.id FROM (SELECT id, g FROM t ORDER BY g <-> ST_Point(50, 50) LIMIT 3) AS s")]
    public async Task Select_DistanceOrder_ShouldReadTheIndex(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("nearest", new());
        await using var session = await SetupAsync(engine);

        // Act
        var rows = await RowsAsync(session, sql);

        // Assert: row 1301 is the point (50 50), and its neighbours at distance 2 tie in insertion order.
        rows.Select(row => row[0]).ShouldBe(new object?[] { 1301, 1250, 1300 }.Take(rows.Count));
        rows.Count.ShouldBeGreaterThanOrEqualTo(2);
        var plan = await RowsAsync(session, "EXPLAIN " + sql);
        plan.ShouldContain(row => Equals(row[2], "SpatialNearestScan") && Equals(row[4], "near"));
        plan.ShouldNotContain(row => ((string?)row[5] ?? "").Contains("unused", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should sort and explain why")]
    [InlineData("SELECT id FROM t ORDER BY g <-> ST_Point(50, 50)", "no LIMIT")]
    [InlineData("SELECT id FROM t ORDER BY g <-> ST_Point(50, 50) DESC LIMIT 3", "descending order")]
    [InlineData("SELECT id FROM t ORDER BY g <-> ST_Point(50, 50), id LIMIT 3", "ORDER BY has a second key")]
    [InlineData("SELECT DISTINCT id, g <-> ST_Point(50, 50) FROM t ORDER BY 2 LIMIT 3", "DISTINCT")]
    [InlineData("SELECT id FROM t ORDER BY g <-> ST_Point(50, 50) LIMIT 3 FOR UPDATE", "row locks")]
    [InlineData("SELECT id FROM t WHERE kind < (SELECT MAX(kind) FROM t) ORDER BY g <-> ST_Point(50, 50) LIMIT 3", "a subquery or an outer reference")]
    [InlineData("SELECT id FROM t WHERE GEN_RANDOM_UUID() IS NOT NULL ORDER BY g <-> ST_Point(50, 50) LIMIT 3", "a volatile expression")]
    [InlineData("SELECT id FROM t ORDER BY other <-> ST_Point(50, 50) LIMIT 3", "column has no spatial index")]
    [InlineData("SELECT id FROM t WHERE id = 7 ORDER BY g <-> ST_Point(50, 50) LIMIT 3", "unique seek")]
    [InlineData("SELECT id FROM t ORDER BY g <-> other LIMIT 3", "origin is not a literal or parameter")]
    [InlineData("SELECT id FROM t ORDER BY g <-> ST_Point(50, 50) LIMIT 0 OFFSET 2", "LIMIT 0")]
    [InlineData("SELECT id FROM t ORDER BY g <-> ST_Point(50, 50) LIMIT 4000 OFFSET 97", "LIMIT plus OFFSET exceeds 4096")]
    [InlineData("SELECT id FROM t ORDER BY g <-> CAST(NULL AS GEOMETRY) LIMIT 3", "origin is NULL")]
    [InlineData("SELECT id FROM t ORDER BY g <-> geometry 'POINT EMPTY' LIMIT 3", "origin is not one point")]
    [InlineData("SELECT id FROM t ORDER BY g <-> geometry 'LINESTRING(1 1,2 2)' LIMIT 3", "origin is not one point")]
    [InlineData("SELECT id FROM t ORDER BY g <-> ST_Point(50, 50, 3857) LIMIT 3", "origin SRID differs from declared SRID")]
    [InlineData("SELECT id FROM t ORDER BY g <-> ST_Point(101, 50) LIMIT 3", "origin is outside the index extent")]
    [InlineData("SELECT id FROM t ORDER BY g <-> ST_Point(50, 50) LIMIT 300", "too few rows for this LIMIT")]
    public async Task Select_OtherOrder_ShouldKeepTheSort(string sql, string reason)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("nearest-reasons", new());
        await using var session = await SetupAsync(engine);

        // Act
        var plan = await RowsAsync(session, "EXPLAIN " + sql);

        // Assert
        plan.ShouldContain(row => ((string?)row[5] ?? "").Contains("NEAREST unused: " + reason, StringComparison.Ordinal),
            string.Join('\n', plan.Select(row => string.Join(" | ", row))));
        plan.ShouldNotContain(row => Equals(row[2], "SpatialNearestScan"));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should check the origin and the counts of each binding")]
    public async Task Select_Parameters_ShouldChooseForEachBinding()
    {
        // Arrange
        const string sql = "SELECT id FROM t ORDER BY g <-> @o LIMIT @n";
        await using var engine = SqlDatabaseEngine.Create("nearest-parameters", new());
        await using var session = await SetupAsync(engine);

        // Act and assert
        (await PathAsync("POINT(50 50)", 0, 3)).ShouldBe(chosen);
        (await PathAsync("POINT(50 50)", 0, 1000)).ShouldBe("scan");
        (await PathAsync("LINESTRING(1 1,2 2)", 0, 3)).ShouldBe("scan");
        (await PathAsync("POINT(0 100)", 0, 3)).ShouldBe(chosen);
        await Should.ThrowAsync<DatabaseException>(() => PathAsync("POINT(50 50)", 7, 3));
        (await PathAsync("POINT(1 1)", 0, 3)).ShouldBe(chosen);

        async Task<string?> PathAsync(string wkt, int srid, int limit)
        {
            var parameters = new Dictionary<string, object?> { ["o"] = DatabaseGeometry.Parse(wkt, srid), ["n"] = limit };
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, CancellationToken.None);
            int count = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { count++; }
            count.ShouldBe(limit);
            return session.LastStatementMetrics!.AccessPath;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should place NULL, empty and outside rows as the sort does")]
    public async Task Select_RowsWithoutCells_ShouldKeepTheirPlace()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("nearest-unmeasured", new());
        await using var session = await SetupAsync(engine);
        await ExecuteAsync(session, """
            INSERT INTO t VALUES (9001,0,'POINT EMPTY',NULL),(9002,1,NULL,NULL),(9003,0,'POLYGON EMPTY',NULL),(9004,1,NULL,NULL),
                (9005,0,'POLYGON((-500 -500,500 -500,500 500,-500 500,-500 -500))',NULL),(9006,0,'POINT(0 -1)',NULL)
            """);

        // Act and assert: NULL sorts first by default, and an outside row can be the nearest one.
        await CheckAsync("LIMIT 6", 9001, 9002, 9003, 9004, 1, 9005);
        await CheckAsync("LIMIT 3 OFFSET 2", 9003, 9004, 1);
        await CheckAsync("LIMIT 3", 9001, 9002, 9003);
        await CheckAsync("NULLS LAST LIMIT 3", 1, 9005, 9006);
        await CheckAsync("LIMIT 3", 9002, 9004, 9005, "WHERE id > 5000 AND kind = 1 OR id = 9005");
        await CheckAsync("LIMIT 2", 9001, 9003, "WHERE g IS NOT NULL");
        await CheckAsync("LIMIT 2", 1, 9005, "WHERE ST_DWithin(g, ST_Point(0,0), 50)");
        await ExecuteAsync(session, "DELETE FROM t WHERE id = 9001");
        await ExecuteAsync(session, "UPDATE t SET g = 'POINT(0 0)' WHERE id = 9002");
        await ExecuteAsync(session, "UPDATE t SET g = NULL WHERE id = 1");
        await CheckAsync("LIMIT 3", 9003, 9004, 1);
        await CheckAsync("NULLS LAST LIMIT 2", 9005, 9002);

        async Task CheckAsync(string page, params object[] expected)
        {
            string where = expected[^1] as string ?? "";
            var rows = await RowsAsync(session, $"SELECT id FROM t {where} ORDER BY g <-> ST_Point(0,0) {page}");
            session.LastStatementMetrics!.AccessPath.ShouldBe(chosen, page + where);
            rows.Select(row => row[0]).ShouldBe(expected.Where(value => value is int), page + where);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should end with the NULL and empty rows in the order of the table")]
    public async Task Select_FewShapesNullsLast_ShouldAppendTheRest()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("nearest-last", new());
        await using var session = await SetupAsync(engine, rows: 3);
        for (int start = 1001; start < 2501; start += 100)
        {
            await ExecuteAsync(session, "INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(start, 100).Select(id =>
                $"({id},0,{(id % 2 == 0 ? "NULL" : "'POINT EMPTY'")},NULL)")));
        }

        // Act
        var rows = await RowsAsync(session, "SELECT id FROM t ORDER BY g <-> ST_Point(0, 2) NULLS LAST LIMIT 4 OFFSET 2");

        // Assert
        session.LastStatementMetrics!.AccessPath.ShouldBe(chosen);
        rows.ShouldBe([[3], [1001], [1002], [1003]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should leave a tie to a sort that reads the rows by a key")]
    [InlineData("NULLS LAST LIMIT 1", chosen, 1301)]
    [InlineData("NULLS LAST LIMIT 2", "seek:by_kind", 1301, 1351)]
    [InlineData("NULLS LAST LIMIT 3", "seek:by_kind", 1301, 1351, 1251)]
    [InlineData("LIMIT 1", "seek:by_kind", 9002)]
    [InlineData("LIMIT 3", "seek:by_kind", 9002, 9001, 1301)]
    public async Task Select_TieInAnIndexRange_ShouldKeepTheOrderOfTheKey(string page, string path, params int[] expected)
    {
        // Arrange: in kind 0 the rows 1251 and 1351 are the two nearest ones to row 1301, at one distance.
        // The far rows of this kind make the sort dear enough for the search.
        await using var engine = SqlDatabaseEngine.Create("nearest-ties", new());
        await using var session = await SetupAsync(engine);
        await ExecuteAsync(session, "CREATE INDEX by_kind ON t(kind, id DESC)");
        await ExecuteAsync(session, "INSERT INTO t SELECT id, 0, 'POINT(1 1)', NULL FROM GENERATE_SERIES(3001, 3200) AS far(id)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (9001,0,NULL,NULL),(9002,0,NULL,NULL)");

        // Act
        var rows = await RowsAsync(session, $"SELECT id FROM t WHERE kind = 0 ORDER BY g <-> ST_Point(50, 50) {page}");

        // Assert
        session.LastStatementMetrics!.AccessPath.ShouldBe(path);
        rows.Select(row => (int)row[0]!).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should give up after a bounded part of the table")]
    public async Task Select_FilterWithoutMatches_ShouldReturnToTheSort()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("nearest-gives-up", new());
        await using var session = await SetupAsync(engine);
        const string sql = "SELECT id FROM t WHERE kind = 77 ORDER BY g <-> ST_Point(50, 50) LIMIT 3";

        // Act
        (await RowsAsync(session, sql)).ShouldBeEmpty();
        string? path = session.LastStatementMetrics!.AccessPath;
        var estimate = await RowsAsync(session, "EXPLAIN " + sql);
        var plan = await RowsAsync(session, "EXPLAIN ANALYZE " + sql);

        // Assert
        path.ShouldBe("scan");
        long limit = Number(estimate, @"work_limit=(\d+)");
        limit.ShouldBe(2601 * 3 / 4);
        plan.ShouldNotContain(row => Equals(row[2], "SpatialNearestScan"));
        Number(plan, @"NEAREST unused: the search gave up after (\d+) candidates").ShouldBeInRange(10, 100);
        var served = await RowsAsync(session, "EXPLAIN ANALYZE " + sql.Replace("= 77", "<> 7", StringComparison.Ordinal));
        served.ShouldContain(row => Equals(row[2], "SpatialNearestScan"));
        Number(served, @"candidates=(\d+)").ShouldBeLessThan(100);

        static long Number(List<object?[]> rows, string pattern) => rows.Select(row => Regex.Match((string?)row[5] ?? "", pattern))
            .Where(match => match.Success).Select(match => long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ShouldHaveSingleItem();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should sort when the statement has no memory for the search or its rows")]
    [InlineData(66_000)]
    [InlineData(66_300)]
    public async Task Select_SmallBudget_ShouldReturnToTheSort(long budget)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("nearest-memory", new() { StatementMemoryBudget = budget });
        await using var session = await SetupAsync(engine, rows: 1200);

        // Act
        var rows = await RowsAsync(session, "SELECT id FROM t ORDER BY g <-> ST_Point(0, 0) LIMIT 2");

        // Assert
        rows.ShouldBe([[1], [2]]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("scan");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should compare the search with the rows of a spatial filter")]
    [InlineData("ST_DWithin(g, ST_Point(50, 50), 10)", 3, "spatial:near", 81)]
    [InlineData("ST_DWithin(g, ST_Point(50, 50), 10)", 2000, "spatial:near", 81)]
    [InlineData("ST_Intersects(g, geometry 'POLYGON((0 0,49 0,49 100,0 100,0 0))')", 3, chosen, 1275)]
    [InlineData("ST_Intersects(g, geometry 'POLYGON((0 0,49 0,49 100,0 100,0 0))')", 2000, "spatial:near", 1275)]
    public async Task Select_SpatialFilter_ShouldCountItsRows(string where, int limit, string path, int matches)
    {
        // Arrange: the filter refuses the NULL rows, which sort first. The search does not read them.
        await using var engine = SqlDatabaseEngine.Create("nearest-filter", new());
        await using var session = await SetupAsync(engine);
        await ExecuteAsync(session, "INSERT INTO t SELECT id, 0, NULL, NULL FROM GENERATE_SERIES(5000, 5599) AS empty(id)");
        string sql = $"SELECT id FROM t WHERE {where} ORDER BY g <-> ST_Point(50, 50)";

        // Act
        var rows = await RowsAsync(session, $"{sql} LIMIT {limit}");
        string? used = session.LastStatementMetrics!.AccessPath;

        // Assert
        used.ShouldBe(path);
        rows.Count.ShouldBe(Math.Min(limit, matches));
        rows.ShouldBe((await RowsAsync(session, sql + ", id")).Take(limit));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should measure across the date line, the poles and more than half the globe")]
    public async Task Select_Globe_ShouldMatchTheSort()
    {
        // Arrange: the rows without a shape make the table large, so the search may read every shape.
        await using var engine = SqlDatabaseEngine.Create("nearest-globe", new());
        await using var session = await (await engine.CreateDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT, g GEOGRAPHY)");
        await ExecuteAsync(session, "INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(100, 2000).Select(i => $"({i},NULL)")));
        await ExecuteAsync(session, """
            INSERT INTO t VALUES (1,'POINT(179.5 0)'),(2,'POINT(-179.5 0)'),(3,'POINT(180 0)'),(4,'POINT(-180 0)'),(5,'POINT(12 90)'),
                (6,'POINT(-77 90)'),(7,'POINT(5 -90)'),(8,'POINT(0 0)'),(9,'POINT(-1 -1)'),(10,'LINESTRING(178 3,-178 3)'),
                (11,'POLYGON((170 -20,-170 -20,-170 -10,170 -10,170 -20))'),(12,'POLYGON((-135 80,-45 80,45 80,135 80,-135 80))'),(13,'POINT(40 -30)')
            """);
        await ExecuteAsync(session, "CREATE INDEX near ON t USING SPATIAL(g)");

        // Act and assert: 13 rows include the far side of the globe.
        foreach (string origin in new[] { "POINT(-180 0)", "POINT(180 0)", "POINT(180 90)", "POINT(30 -90)", "POINT(1 1)", "POINT(-140 30)", "POINT(45 35.26439)" })
        {
            await CheckAsync(origin, 2, "WHERE g IS NOT NULL");
            await CheckAsync(origin, 13, "WHERE g IS NOT NULL");
        }

        async Task CheckAsync(string origin, int limit, string where)
        {
            string sql = $"SELECT id, g <-> geography '{origin}' FROM t {where} ORDER BY 2";
            var expected = await RowsAsync(session, $"{sql}, id * 0 LIMIT {limit}");
            session.LastStatementMetrics!.AccessPath.ShouldBe("scan");
            (await RowsAsync(session, $"{sql} LIMIT {limit}")).ShouldBe(expected, origin + where);
            session.LastStatementMetrics!.AccessPath.ShouldBe(chosen, origin + where);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should fail on an invalid stored geography as the sort does")]
    [InlineData("LIMIT 2")]
    [InlineData("NULLS LAST LIMIT 2")]
    [InlineData("LIMIT 5")]
    public async Task Select_InvalidGeography_ShouldFail(string page)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("nearest-invalid", new());
        await using var session = await (await engine.CreateDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT, g GEOGRAPHY)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (0,NULL),(1,NULL),(2,NULL)," +
            string.Join(',', Enumerable.Range(3, 1500).Select(i => $"({i},'POINT({i % 60} {i / 60})')")) + ",(9999,'LINESTRING(0 0,180 0)')");
        await ExecuteAsync(session, "CREATE INDEX near ON t USING SPATIAL(g)");
        string sql = "SELECT id FROM t {0} ORDER BY g <-> geography 'POINT(30 7)' " + page;

        // Act
        var plan = await RowsAsync(session, "EXPLAIN " + sql.Replace("{0}", "", StringComparison.Ordinal));
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql.Replace("{0}", "", StringComparison.Ordinal)));
        var rows = await RowsAsync(session, sql.Replace("{0}", "WHERE id <> 9999", StringComparison.Ordinal));

        // Assert
        plan.ShouldContain(row => Equals(row[2], "SpatialNearestScan"));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02055");
        rows.Count.ShouldBe(page == "LIMIT 5" ? 5 : 2);
        session.LastStatementMetrics!.AccessPath.ShouldBe(chosen);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should leave an error in WHERE to the sort")]
    [InlineData("10 / kind > 0 AND id < 900", 3)]
    [InlineData("kind + 2147483000 > 0 AND id < 900", 3)]
    [InlineData("10 / kind > 0", null)]
    public async Task Select_FailingCondition_ShouldReturnWhatTheSortReturns(string where, int? count)
    {
        // Arrange: the rows below 900 have a valid kind, and the rows near the origin do not.
        await using var engine = SqlDatabaseEngine.Create("nearest-errors", new());
        await using var session = await SetupAsync(engine);
        await ExecuteAsync(session, "UPDATE t SET kind = CASE WHEN id < 900 THEN 1 WHEN id % 2 = 0 THEN 0 ELSE 1000 END");
        string sql = $"SELECT id FROM t WHERE {where} ORDER BY g <-> ST_Point(50, 50) LIMIT 3";

        // Act
        var plan = await RowsAsync(session, "EXPLAIN " + sql);
        var rows = count is null ? null : await RowsAsync(session, sql);
        string? path = session.LastStatementMetrics!.AccessPath;
        var failure = count is null ? await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql)) : null;

        // Assert
        plan.ShouldContain(row => Equals(row[2], "SpatialNearestScan"), string.Join('\n', plan.Select(row => string.Join(" | ", row))));
        rows?.Select(row => row[0]).ShouldBe([893, 892, 894]);
        if (failure is null) { path.ShouldStartWith("seek:"); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should count the entries of a covering index")]
    [InlineData("SELECT kind FROM t WHERE id = 7 ORDER BY g <-> ST_Point(50, 50) LIMIT 1", "unique seek")]
    [InlineData("SELECT kind FROM t WHERE kind = 7 ORDER BY g <-> ST_Point(50, 50) LIMIT 1", "too few rows for this LIMIT")]
    [InlineData("SELECT kind FROM t WHERE kind BETWEEN 1 AND 8 ORDER BY g <-> ST_Point(50.5, 50) LIMIT 10", null)]
    public async Task Select_CoveringIndex_ShouldCountItsEntries(string sql, string? reason)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("nearest-covering", new());
        await using var session = await SetupAsync(engine);
        await ExecuteAsync(session, "CREATE UNIQUE INDEX by_id ON t(id) INCLUDE (kind, g)");
        await ExecuteAsync(session, "CREATE INDEX by_kind ON t(kind) INCLUDE (g)");

        // Act
        var plan = await RowsAsync(session, "EXPLAIN " + sql);

        // Assert
        string text = string.Join('\n', plan.Select(row => string.Join(" | ", row)));
        if (reason is null) { plan.ShouldContain(row => Equals(row[2], "SpatialNearestScan"), text); }
        else
        {
            plan.ShouldContain(row => Equals(row[2], "IndexOnlyScan"), text);
            text.ShouldContain("NEAREST unused: " + reason, Case.Sensitive);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should count positions whose rows are gone")]
    public async Task Select_PositionsWithoutRows_ShouldReturnToTheSort()
    {
        // Arrange: an undone INSERT leaves its positions in the index, here nearer to the origin than any row.
        await using var engine = SqlDatabaseEngine.Create("nearest-gone", new());
        await using var session = await SetupAsync(engine);
        const string sql = "SELECT id FROM t ORDER BY g <-> ST_Point(51, 51) LIMIT 3";
        var expected = await RowsAsync(session, sql);
        session.LastStatementMetrics!.AccessPath.ShouldBe(chosen);

        // Act
        await ExecuteAsync(session, "BEGIN");
        await ExecuteAsync(session, """
            INSERT INTO t SELECT id, 0, ST_Point(50.5 + (id % 40) * 0.02, 50.5 + (id / 40 % 40) * 0.02), NULL
            FROM GENERATE_SERIES(10000, 11199) AS gone(id)
            """);
        await ExecuteAsync(session, "ROLLBACK");
        var rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe(expected);
        session.LastStatementMetrics!.AccessPath.ShouldBe("scan");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should leave the whole SQL/JSON allowance to the sort")]
    public async Task Select_JsonConditionWithoutMatches_ShouldCountTheVisitsOfTheSort()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("nearest-json", new());
        await using var session = await SetupAsync(engine);
        const string sql = "SELECT id FROM t WHERE JSON_EXISTS(JSON_OBJECT('kind' VALUE kind), '$.kind ? (@ == 77)') ORDER BY g <-> ST_Point(50, 50) LIMIT 3";

        // Act
        (await RowsAsync(session, sql)).ShouldBeEmpty();
        long visits = SqlJsonPathExecution.VisitsFor(session.LastStatementMetrics!);
        var plan = await RowsAsync(session, "EXPLAIN ANALYZE " + sql);
        await ExecuteAsync(session, "DROP INDEX near ON t");
        (await RowsAsync(session, sql)).ShouldBeEmpty();

        // Assert
        plan.ShouldContain(row => ((string?)row[5] ?? "").Contains("NEAREST unused: the search gave up after ", StringComparison.Ordinal));
        visits.ShouldBeGreaterThan(2601);
        visits.ShouldBe(SqlJsonPathExecution.VisitsFor(session.LastStatementMetrics!));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial nearest: Should keep the snapshot of a reader and the rows of a writer")]
    public async Task Select_OpenTransactions_ShouldReadTheirOwnVersions()
    {
        // Arrange
        const string sql = "SELECT id FROM t ORDER BY g <-> ST_Point(50, 50) LIMIT 2";
        await using var engine = SqlDatabaseEngine.Create("nearest-versions", new());
        await using var writer = await SetupAsync(engine);
        var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        (await RowsAsync(reader, sql)).ShouldBe([[1301], [1250]]);

        // Act
        await ExecuteAsync(writer, "BEGIN");
        await ExecuteAsync(writer, "DELETE FROM t WHERE id = 1301");
        await ExecuteAsync(writer, "UPDATE t SET g = 'POINT(50.5 50)' WHERE id = 1");
        var own = await RowsAsync(writer, sql);
        await ExecuteAsync(writer, "COMMIT");
        var old = await RowsAsync(reader, sql);
        string? path = reader.LastStatementMetrics!.AccessPath;
        await pin.CommitAsync(CancellationToken.None);

        // Assert
        own.ShouldBe([[1], [1250]]);
        old.ShouldBe([[1301], [1250]]);
        path.ShouldBe(chosen);
        (await RowsAsync(reader, sql)).ShouldBe([[1], [1250]]);
    }

    // Row 51 * (x / 2) + y / 2 + 1 is the point (x y) for the even positions from 0 through 100.
    private static async Task<SqlDatabaseSession> SetupAsync(SqlDatabaseEngine engine, int rows = 2601)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY, kind INT, g GEOMETRY(GEOMETRY,0), other GEOMETRY(POINT,0))");
        await ExecuteAsync(session, "CREATE INDEX near ON t USING SPATIAL(g) WITH (xmin=0,ymin=0,xmax=100,ymax=100)");
        for (int start = 0; start < rows; start += 100)
        {
            await ExecuteAsync(session, "INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(start, Math.Min(100, rows - start)).Select(i =>
                $"({i + 1},{i % 10},'POINT({i / 51 * 2} {i % 51 * 2})','POINT(1 1)')")));
        }
        return session;
    }
}
