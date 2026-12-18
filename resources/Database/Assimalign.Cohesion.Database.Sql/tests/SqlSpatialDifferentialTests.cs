using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSpatialDifferentialTests
{
    private const string rows = """
        (1,'POINT(0 0)','POINT(179 0)','POINT(1 2)'),
        (2,NULL,NULL,NULL),
        (3,'POINT EMPTY','POLYGON EMPTY','SRID=4326;POINT EMPTY'),
        (4,'LINESTRING(-20 0,20 0)','LINESTRING(179 0,-179 0)',NULL),
        (5,'POLYGON((-2 -2,2 -2,2 2,-2 2,-2 -2))','POLYGON((-135 80,-45 80,45 80,135 80,-135 80))',NULL),
        (6,'MULTIPOINT((-11 0),(11 0))','MULTIPOINT((180 0),(0 -90))',NULL),
        (7,'MULTILINESTRING((-6 -6,6 6),(-6 6,6 -6))','MULTILINESTRING((170 0,-170 0),(10 80,10 90))',NULL),
        (8,'MULTIPOLYGON(((0 0,0 2,2 2,0 0)),((7 7,7 9,9 9,7 7)))','MULTIPOLYGON(((1 1,2 1,2 2,1 1)),((20 20,21 20,21 21,20 20)))',NULL),
        (9,'GEOMETRYCOLLECTION(POINT(1 1),LINESTRING(-8 2,7 2))','GEOMETRYCOLLECTION(POINT(0 90),POINT(5 1))',NULL),
        (10,'POINT(10 -10)','POINT(30 -90)',NULL),
        (11,'POLYGON((-10 -10,10 -10,10 10,-10 10,-10 -10))','POINT(120 90)',NULL),
        (12,'POINT(12 0)','POINT(-180 0)','SRID=3857;POINT(1 2)'),
        (13,'LINESTRING(10 0,12 3)','POINT(-179 0)',NULL),
        (14,'LINESTRING(1 2,2 1)','POINT(0 0)',NULL),
        (15,'POLYGON((8 -3,14 -3,14 3,8 3,8 -3))','POLYGON((170 -5,-170 -5,-170 5,170 5,170 -5))',NULL)
        """;

    [Fact(DisplayName = "Cohesion Test [Sql] - Both spatial argument orders match an unindexed twin through changes and savepoints")]
    public async Task Select_SpatialCandidates_ShouldMatchEveryExactResult()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-diff", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session);
        await InvalidAsync(session);
        await BothAsync(session, "INSERT INTO {0} VALUES (1,'POINT(0 0)','POINT(0 0)','POINT(0 0)')");
        await InvalidAsync(session);
        await BothAsync(session, "DELETE FROM {0}");
        await BothAsync(session, "INSERT INTO {0} VALUES " + rows);
        await InvalidAsync(session);
        await CompareAsync(session, "ST_Intersects(loose,ST_Point(1,2))");
        await CompareAsync(session, "ST_Intersects(loose,ST_Point(1,2)) AND ST_Intersects(g,ST_Point(99,99))");
        await CompareAsync(session, "ST_X(g) = 15 AND ST_Intersects(g,ST_Point(99,99))");
        await CorpusAsync(session);
        await ExecuteAsync(session, "BEGIN");
        await BothAsync(session, "UPDATE {0} SET g='POINT(14 0)',e='POINT(0 90)' WHERE id=1");
        await BothAsync(session, "DELETE FROM {0} WHERE id=4");
        await ExecuteAsync(session, "SAVEPOINT mark");
        await BothAsync(session, "DELETE FROM {0} WHERE id=11");
        await BothAsync(session, "UPDATE {0} SET g='POINT(0 0)',e=NULL WHERE id=12");
        await CorpusAsync(session);
        await ExecuteAsync(session, "ROLLBACK TO mark");
        await CorpusAsync(session);
        await ExecuteAsync(session, "ROLLBACK");
        await CorpusAsync(session);
        await BothAsync(session, "DELETE FROM {0}");
        await BothAsync(session, """
            INSERT INTO {0} VALUES (1,'POINT(12 0)',NULL,NULL),(2,'LINESTRING(9 0,14 0)',NULL,NULL),
                (3,'POLYGON((-12 -1,12 -1,12 1,-12 1,-12 -1))',NULL,NULL)
            """);
        await CorpusAsync(session);
    }

    private static async Task SetupAsync(SqlDatabaseSession session)
    {
        await BothAsync(session, "CREATE TABLE {0}(id int,g geometry(geometry,0),e geography,loose geometry)");
        await BothAsync(session, "CREATE INDEX by_id ON {0}(id)");
        await ExecuteAsync(session, "CREATE INDEX planar ON keyed USING SPATIAL(g) WITH (xmin=-10,ymin=-10,xmax=10,ymax=10)");
        await ExecuteAsync(session, "CREATE INDEX earth ON keyed USING SPATIAL(e)");
    }

    private static async Task BothAsync(SqlDatabaseSession session, string sql)
    {
        foreach (string table in new[] { "plain", "keyed" })
        { await ExecuteAsync(session, sql.Replace("{0}", table)); }
    }

    private static async Task CorpusAsync(SqlDatabaseSession session)
    {
        foreach (bool geographic in new[] { false, true })
        {
            string family = geographic ? "geography" : "geometry";
            string column = geographic ? "e" : "g";
            string[] shapes = geographic
                ? ["POINT(180 0)", "POINT(0 90)", "POINT(0 -90)", "LINESTRING(179 0,-179 0)", "POLYGON((170 -5,-170 -5,-170 5,170 5,170 -5))"]
                : ["POINT(0 0)", "POINT(10 -10)", "POINT(12 0)", "POINT(9 0)", "LINESTRING(1 1,2 2)", "POLYGON((-1 -1,1 -1,1 1,-1 1,-1 -1))"];
            foreach (string wkt in shapes)
            {
                var geometry = DatabaseGeometry.Parse(wkt, geographic ? 4326 : 0);
                object shape = geographic ? DatabaseGeography.Create(geometry) : geometry;
                foreach (bool parameter in new[] { false, true })
                {
                    foreach (bool reverse in new[] { false, true })
                    {
                        string query = parameter ? "@q" : $"{family} '{wkt}'";
                        string a = reverse ? query : column, b = reverse ? column : query;
                        var bindings = parameter ? new Dictionary<string, object?> { ["q"] = shape } : null;
                        string index = geographic ? "earth" : "planar";
                        foreach (string op in new[] { "Intersects", "Contains", "Within", "Covers" })
                        {
                            await CompareAsync(session, $"ST_{op}({a},{b})", bindings, index);
                        }
                        if (!geographic) { await CompareAsync(session, $"{a} && {b}", bindings, index); }
                        foreach (bool spheroid in geographic ? new[] { true, false } : new[] { true })
                        {
                            string radius = geographic ? "200000" : "3";
                            string flag = geographic ? spheroid ? ",true" : ",false" : "";
                            if (bindings is not null)
                            {
                                bindings["d"] = geographic ? 200000d : 3d;
                                radius = "@d";
                                if (geographic) { bindings["s"] = spheroid; flag = ",@s"; }
                            }
                            await CompareAsync(session, $"ST_DWithin({a},{b},{radius}{flag})", bindings, index);
                        }
                    }
                }
            }
        }
    }

    private static async Task InvalidAsync(SqlDatabaseSession session)
    {
        foreach (string predicate in new[]
        {
            "ST_DWithin(g,ST_Point(0,0),-1)", "ST_DWithin(e,geography 'POINT(0 0)',1,42)",
            "ST_DWithin(geography 'POINT(0 0)',e,25000000,false)", "ST_DWithin(e,geography 'POINT(0 0)',25000000,true)",
            "ST_Intersects(g,ST_Point(1000,1000,4326))", "ST_Within(geometry 'SRID=1;POINT EMPTY',g)",
            "ST_Intersects(g,geometry 'POINT(no)')", "ST_Intersects(e,geography 'LINESTRING(0 0,180 0)')",
            "ST_Contains(g,geometry 'POLYGON((0 0,1 1,0 1,1 0,0 0))')", "ST_DWithin(g,ST_Point(0,0),100)",
            "ST_Covers(e,geography 'POLYGON((0 0,120 0,-120 0,0 0))')", "ST_Intersects(g,geometry 'POINT EMPTY')",
            "e && geography 'POINT(1 1)'", "geography 'LINESTRING(0 0,1 1)' && e",
            "ST_DWithin(g,ST_Point(0,0),NULL)", "ST_Intersects(g,NULL)"
        }) { await CompareAsync(session, predicate); }
        foreach (double distance in new[] { -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            await CompareAsync(session, "ST_DWithin(g,ST_Point(0,0),@d)", new() { ["d"] = distance });
            await CompareAsync(session, "ST_DWithin(geography 'POINT(0 0)',e,@d,false)", new() { ["d"] = distance });
        }
        await CompareAsync(session, "ST_Intersects(@q,g)", new() { ["q"] = DatabaseGeometry.Parse("POINT(123 456)", 1) });
        await CompareAsync(session, "ST_DWithin(e,geography 'POINT(0 0)',1,@s)", new() { ["s"] = "bad" });
        await CompareAsync(session, "ST_Intersects(g,CAST(@q AS geometry))", new() { ["q"] = "invalid" });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Disjoint stored geography failures remain observable")]
    [InlineData("LINESTRING(0 0,180 0)")]
    [InlineData("POLYGON((0 0,120 0,-120 0,0 0))")]
    public async Task Select_InvalidStoredGeography_ShouldPreserveError(string wkt)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-invalid", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session);
        await BothAsync(session, "INSERT INTO {0} VALUES(1,NULL,'" + wkt + "',NULL)");
        foreach (string args in new[] { "e,geography 'POINT(0 89)'", "geography 'POINT(0 89)',e" })
        {
            foreach (string op in new[] { "Intersects", "Contains", "Within", "Covers" })
            { await CompareAsync(session, $"ST_{op}({args})"); }
            await CompareAsync(session, $"ST_DWithin({args},0,true)");
            await CompareAsync(session, $"ST_DWithin({args},0,false)");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - ST_Covers preserves collection budget errors for disjoint stored rows")]
    public async Task Select_DeepCollection_ShouldKeepWrapFailure()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-deep", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session);
        string deep = string.Concat(Enumerable.Repeat("GEOMETRYCOLLECTION(", 31)) + "POINT(5 5)" + new string(')', 31);
        await BothAsync(session, "INSERT INTO {0} VALUES(1,'" + deep + "',NULL,NULL)");
        await CompareAsync(session, "ST_Covers(g,geometry 'LINESTRING(0 0,1 1)')", expectedCode: "CS02022");
        await CompareAsync(session, "ST_Covers(geometry 'LINESTRING(0 0,1 1)',g)", expectedCode: "CS02022");
    }

    private static async Task CompareAsync(SqlDatabaseSession session, string predicate,
        Dictionary<string, object?>? parameters = null, string? expectedIndex = null, string? expectedCode = null)
    {
        var exact = await ReadAsync("plain", predicate);
        var indexed = await ReadAsync("keyed", predicate);
        indexed.ShouldBe(exact, predicate);
        if (expectedCode is not null) { exact.ShouldBe(expectedCode, predicate); }
        if (expectedIndex is not null)
        {
            indexed.StartsWith("rows", StringComparison.Ordinal).ShouldBeTrue(predicate + " " + indexed);
            session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:" + expectedIndex, predicate);

            // Compete with the same bounded B-tree on both twins. Either access
            // path must preserve the ordered result across updates and rollbacks.
            string mixed = $"id >= 3 AND id <= 9 AND {predicate}";
            var baseline = await ReadAsync("plain", mixed);
            baseline.StartsWith("rows", StringComparison.Ordinal).ShouldBeTrue(mixed + " " + baseline);
            (await ReadAsync("keyed", mixed)).ShouldBe(baseline, mixed);
        }

        async Task<string> ReadAsync(string table, string filter)
        {
            try
            {
                string sql = $"SELECT id FROM {table} WHERE {filter} ORDER BY id";
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, CancellationToken.None);
                var ids = new List<int>();
                await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { ids.Add((int)row.GetValue(0)!); }
                return "rows " + string.Join(',', ids);
            }
            catch (DatabaseException failure) { return string.Join(',', failure.Diagnostics.Select(d => d.Code)); }
        }
    }
}
