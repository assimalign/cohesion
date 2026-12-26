using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Indexing;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphPointIndexTests
{
    private const string ddl = "CREATE POINT INDEX ix FOR (n:N) ON (n.p)";
    private const string unit = " OPTIONS {cartesianMin:[0,0],cartesianMax:[1,1]}";

    [Fact(DisplayName = "Cohesion Test [Graph] - Point definitions, effective extents, names, SHOW and owner drops")]
    public async Task Execute_PointDefinitions_ShouldShareTargetsAndCascade()
    {
        await using var engine = GraphDatabaseEngine.Create("schema", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("CREATE POINT INDEX FOR (n:N) ON n.p");
        (await session.ExecuteAsync("CREATE POINT INDEX IF NOT EXISTS FOR (a:N) ON (a.p) OPTIONS {cartesianMin:[-1000000,-1000000],cartesianMax:[1000000,1000000]}")).AffectedCount.ShouldBe(0);
        await session.ExecuteAsync("CREATE POINT INDEX FOR (n:N) ON n.p" + unit);
        await session.ExecuteAsync("CREATE POINT INDEX edge FOR ()-[r:R]-() ON (r.p)");
        var rows = await RowsAsync(session, "SHOW INDEXES");
        rows.Count.ShouldBe(3);
        rows.ShouldAllBe(index => Equals(index[6], "POINT"));
        rows.Select(item => item[3]).Distinct().Count().ShouldBe(3);
        rows.Single(row => Equals(row[3], "edge"))[6..].ShouldBe(new object?[] { "POINT", "RELATIONSHIP", null, null, null });
        rows.First(row => !Equals(row[3], "edge"))[6..].ShouldBe(new object?[] { "POINT", "NODE", null, null, null });
        await session.ExecuteAsync("DROP LABEL N");
        await session.ExecuteAsync("DROP RELATIONSHIP TYPE R");
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Independent Cartesian, spherical and average height distances")]
    public async Task Execute_Distance_ShouldUseTheReferenceMetric()
    {
        await using var engine = GraphDatabaseEngine.Create("distance", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        var rows = await RowsAsync(session, """
            RETURN point.distance(point({x:3,y:4}),point({x:0,y:0})),
                   point.distance(point({x:3,y:4,z:12}),point({x:0,y:0,z:0})),
                   point.distance(point({srid:0,x:3,y:4}),point({srid:0,x:0,y:0})),
                   point.distance(point({longitude:-0.1278,latitude:51.5074}),point({longitude:-74.006,latitude:40.7128})),
                   point.distance(point({longitude:139.6917,latitude:35.6895}),point({longitude:151.2093,latitude:-33.8688})),
                   point.distance(point({longitude:0,latitude:0,height:100}),point({longitude:90,latitude:0,height:500}))
            """);
        var row = rows.Single();
        row[..3].ShouldBe(new object?[] { 5d, 13d, 5d });
        // Spherical cosine law for London to New York and Tokyo to Sydney, within 1 mm.
        ((double)row[3]!).ShouldBe(5_576_464.745483, 0.001);
        ((double)row[4]!).ShouldBe(7_835_386.370172, 0.001);
        double arc = 6_378_440 * Math.PI / 2;
        ((double)row[5]!).ShouldBe(Math.Sqrt(arc * arc + 400 * 400), 0.001);
        var nulls = await RowsAsync(session, """
            LET a=point({x:0,y:0}), b=point({x:0,y:0,z:0})
            RETURN point.distance(a,b),point.distance(NULL,a),point.distance(a,NULL),
                   point.withinBBox(a,b,a),point.withinBBox(a,a,b),point.withinBBox(b,a,a),
                   point.withinBBox(NULL,a,a),point.withinBBox(a,NULL,a),point.withinBBox(a,a,NULL)
            """);
        nulls.Single().ShouldAllBe(value => value == null);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Non-point properties, variables and expressions give NULL in every spatial argument")]
    public async Task Execute_NonPointValues_ShouldReturnNullInEveryPosition()
    {
        await using var engine = GraphDatabaseEngine.Create("kinds", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:N {p:'other'})");
        foreach (string value in new[] { "n.p", "v", "toString(42)", "1*2", "vector([1,2])", "n" })
        {
            var rows = await RowsAsync(session, $$"""
                MATCH (n:N) LET p=point({x:0,y:0}), v=false
                RETURN point.distance({{value}},p),point.distance(p,{{value}}),
                       point.withinBBox({{value}},p,p),point.withinBBox(p,{{value}},p),point.withinBBox(p,p,{{value}})
                """);
            rows.Single().ShouldBe(new object?[] { null, null, null, null, null }, value);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Wrong spatial literals and direct parameters fail during planning")]
    public async Task Explain_NonPointConstants_ShouldRefuseEveryPosition()
    {
        await using var engine = GraphDatabaseEngine.Create("constants", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        var parameters = new Dictionary<string, object?> { ["bad"] = "other" };
        foreach (string value in new[] { "'x'", "1", "false", "$bad" })
        {
            foreach (string call in new[] { $"point.distance({value},p)", $"point.distance(p,{value})",
                $"point.withinBBox({value},p,p)", $"point.withinBBox(p,{value},p)", $"point.withinBBox(p,p,{value})" })
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () =>
                    await RowsAsync(session, "EXPLAIN LET p=point({x:0,y:0}) RETURN " + call, parameters));
                error.Diagnostics.ShouldContain(d => d.Code == "CG03003", call);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Inclusive box boundaries, reversed axes, height and both sides of the meridian")]
    public async Task Execute_Box_ShouldRespectEveryAxis()
    {
        await using var engine = GraphDatabaseEngine.Create("box", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        foreach (int srid in new[] { 0, 7203, 9157, 4326, 4979 })
        {
            bool geographic = srid is 4326 or 4979;
            bool three = srid is 9157 or 4979;
            GraphPoint P(double x, double y, double z = 1) => GraphPoint.Create(srid, x, y, three ? z : null);
            async Task Check(GraphPoint p, GraphPoint lower, GraphPoint upper, bool expected)
            {
                var values = new Dictionary<string, object?> { ["p"] = p, ["a"] = lower, ["b"] = upper };
                (await RowsAsync(session, "RETURN point.withinBBox($p,$a,$b)", values)).Single()[0].ShouldBe(expected);
            }
            await Check(P(1, 2), P(1, 2), P(3, 4), true);
            await Check(P(3, 4), P(1, 2), P(3, 4), true);
            await Check(P(1, 2), P(1, 4), P(3, 2), false);
            await Check(P(0, 0), P(179, -1), P(-179, 1), false);
            foreach (int x in new[] { -180, -179, 179, 180 })
            { await Check(P(x, 0), P(179, -1), P(-179, 1), geographic); }
            if (three)
            {
                await Check(P(1, 1, 3), P(0, 0, 0), P(2, 2, 2), false);
                await Check(P(1, 1), P(0, 0, 2), P(2, 2, 0), false);
                await Check(P(1, 1, 2), P(0, 0, 0), P(2, 2, 2), true);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - All supported shapes seek and residuals remove same-cell false positives")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_Conjuncts_ShouldSeekAndRecheck(bool edge)
    {
        await using var engine = GraphDatabaseEngine.Create("seek", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("FOR k IN [1,2,3] INSERT (:N {p:point({x:k,y:0}),k:k})-[:R {p:point({x:k,y:0}),k:k}]->(:B)");
        await session.ExecuteAsync((edge ? "CREATE POINT INDEX ix FOR ()-[n:R]-() ON n.p" : ddl) + unit);
        string match = edge ? "MATCH ()-[n:R]->() WHERE " : "MATCH (n:N) WHERE ";
        var values = new Dictionary<string, object?> { ["q"] = GraphPoint.Create(7203, 1, 0), ["r"] = 1 };
        async Task Check(string predicate, string kind, long[] keys, string input = "")
        {
            string query = input + match + predicate + " RETURN n.k";
            var plan = await RowsAsync(session, "EXPLAIN " + query, values);
            var seek = plan.Single(row => Equals(row[2], "PointIndexSeek"));
            seek[4].ShouldBe("ix");
            seek[5]!.ToString()!.ShouldContain("predicate=" + kind);
            (await RowsAsync(session, query, values)).Select(row => (long)row[0]!).ShouldBe(keys, query);
        }
        await Check("n.p=$q", "equality", [1]);
        await Check("n.p=point({x:1,y:0})", "equality", [1]);
        await Check("point.withinBBox(n.p,$q,point({x:2,y:0}))", "box", [1, 2]);
        await Check("point.distance($q,n.p)<=$r", "distance", [1, 2]);
        await Check("point.distance(n.p,$q)<$r", "distance", [1]);
        await Check("$r>=point.distance(n.p,$q) AND n.k>1", "distance", [2]);
        await Check("$r>point.distance($q,n.p)", "distance", [1]);
        await Check("point.distance(p,n.p)<=r", "distance", [1, 2], "LET p=$q,r=$r ");
        await Check("point.distance(n.p,$q)<=0", "distance", [1]);
        await Check("point.distance(n.p,$q)<0", "distance", []);
        await Check("point.distance(n.p,$q)<=NULL", "distance", []);
        await Check("point.withinBBox(n.p,NULL,$q)", "box", []);
        await Check("n.p=NULL", "equality", []);
        session.LastStatementMetrics!.Physical.ShouldBe(0L);
        await Check("point.distance(n.p,NULL)<$r", "distance", []);
        session.LastStatementMetrics!.Physical.ShouldBe(0L);
        await Check("point.withinBBox(n.p,$q,NULL)", "box", []);
        session.LastStatementMetrics!.Physical.ShouldBe(0L);
        await session.ExecuteAsync("INSERT (:Origin {p:point({x:1,y:0}),r:1})");
        await Check("point.distance(n.p,a.p)<=a.r", "distance", [1, 2], "MATCH (a:Origin) ");
        await Check("point.withinBBox(n.p,a.p,a.p)", "box", [1], "MATCH (a:Origin) ");
        await Check("n.p=a.p", "equality", [1], "MATCH (a:Origin) ");
        foreach (string predicate in new[] { "n.p=$q OR n.k=2", "NOT (n.p=$q)", "point.distance(n.p,$q)>0",
            "point.distance(n.p,$q)>=0", "point.distance(n.p,n.p)<1", "point.distance(n.p,$q)<n.k" })
        {
            var plan = await RowsAsync(session, "EXPLAIN " + match + predicate + " RETURN n.k", values);
            plan.ShouldNotContain(row => Equals(row[2], "PointIndexSeek"));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Exact and trigram choices precede ordinal point index selection")]
    public async Task Explain_CompetingIndexes_ShouldPreserveAnchorOrder()
    {
        await using var engine = GraphDatabaseEngine.Create("ordering", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:N {p:point({x:1,y:1}),k:1,s:'abc'})");
        await session.ExecuteAsync(ddl);
        await session.ExecuteAsync("CREATE POINT INDEX first FOR (n:N) ON n.p" + unit);
        await session.ExecuteAsync("CREATE TEXT INDEX grams FOR (n:N) ON (n.s)");
        await session.ExecuteAsync("CREATE INDEX byKey FOR (n:N) ON (n.k)");
        const string start = "EXPLAIN MATCH (n:N) WHERE n.p=point({x:1,y:1})";
        foreach (var (extra, op, name) in new[]
        {
            (" AND n.s CONTAINS 'abc' AND n.k=1", "IndexSeek", "byKey"),
            (" AND n.s CONTAINS 'abc'", "TextIndexSeek", "grams"),
            ("", "PointIndexSeek", "first")
        })
        {
            var plan = await RowsAsync(session, start + extra + " RETURN n.k");
            plan.Single(row => Equals(row[2], op))[4].ShouldBe(name);
        }
        (await RowsAsync(session, "EXPLAIN MATCH (n:N) RETURN n.k ORDER BY point.distance(n.p,point({x:0,y:0})) LIMIT 1"))
            .ShouldNotContain(row => Equals(row[2], "PointIndexSeek"));
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A point index wins over a scan that is at most twice as cheap")]
    [InlineData(20, 10, 10, "nodes", "nodes")]
    [InlineData(21, 10, 10, "nodes", null)]
    [InlineData(10, 20, 20, "edges", "edges")]
    [InlineData(10, 21, 21, "edges", null)]
    [InlineData(20, 15, 12, "nodes", "nodes")]
    [InlineData(20, 15, 12, "nodes edges", "edges")]
    [InlineData(10, 15, 12, "nodes edges", "nodes")]
    public async Task Explain_NearlyEqualScans_ShouldTakeThePointIndex(int sources, int edges, int targets, string indexes, string? expected)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("near", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        var values = new Dictionary<string, object?>
        {
            ["s"] = Enumerable.Range(0, sources).Select(k => (object?)(long)k).ToArray(),
            ["t"] = Enumerable.Range(0, targets).Select(k => (object?)(long)k).ToArray(),
            ["e"] = Enumerable.Range(0, edges).Select(k => (object?)new Dictionary<string, object?>
            { ["k"] = (long)k, ["s"] = (long)(k % sources), ["t"] = (long)(k % targets) }).ToArray(),
            ["q"] = GraphPoint.Create(7203, 3, 0),
        };
        await session.ExecuteAsync("FOR k IN $s INSERT (:S {k:k,p:point({x:k,y:0})})", values);
        await session.ExecuteAsync("FOR k IN $t INSERT (:T {k:k})", values);
        await session.ExecuteAsync("FOR e IN $e MATCH (s:S {k:e.s}),(t:T {k:e.t}) INSERT (s)-[:R {k:e.k,p:point({x:e.k,y:0})}]->(t)", values);
        const string query = "MATCH (s:S)-[r:R]->(t:T) WHERE point.distance(s.p,$q)<=1 AND point.distance(r.p,$q)<=1 RETURN r.k ORDER BY r.k";
        if (indexes.Contains("nodes")) { await session.ExecuteAsync("CREATE POINT INDEX nodes FOR (n:S) ON n.p"); }
        if (indexes.Contains("edges")) { await session.ExecuteAsync("CREATE POINT INDEX edges FOR ()-[n:R]-() ON n.p"); }

        // Act
        var plan = await RowsAsync(session, "EXPLAIN " + query, values);
        var rows = await RowsAsync(session, query, values);

        // Assert
        var seek = plan.SingleOrDefault(row => Equals(row[2], "PointIndexSeek"));
        seek?[4].ShouldBe(expected);
        (seek is null).ShouldBe(expected is null);
        seek?[6].ShouldBe((long)(expected == "nodes" ? sources : edges));
        rows.Select(row => (long)row[0]!).ShouldBe([2, 3, 4]);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Statement-local insertions and replacements supersede committed point entries")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_StatementOverlay_ShouldIncludeNewCoordinatesOnce(bool edge)
    {
        await using var engine = GraphDatabaseEngine.Create("overlay", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:N {k:1,p:point({x:0,y:0})})-[:R {k:1,p:point({x:0,y:0})}]->(:B)");
        await session.ExecuteAsync(edge ? "CREATE POINT INDEX ix FOR ()-[r:R]-() ON (r.p)" : ddl);
        string pattern = edge ? "MATCH ()-[n:R]->()" : "MATCH (n:N)";
        string query = pattern + " WHERE n.p=point({x:1,y:1}) RETURN n.k ORDER BY n.k";
        string move = (edge ? "MATCH ()-[m:R]->()" : "MATCH (m:N)") + " WHERE m.k=1 SET m.p=point({x:1,y:1}) ";
        (await RowsAsync(session, move + query)).Select(row => row[0]).ShouldBe([1L]);
        (await RowsAsync(session, "INSERT (:N {k:2,p:point({x:1,y:1})})-[:R {k:2,p:point({x:1,y:1})}]->(:B) " + query))
            .Select(row => row[0]).ShouldBe([1L, 2L]);
        (await RowsAsync(session, move + query)).Select(row => row[0]).ShouldBe([1L, 2L]);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Every side and corner outside a unit extent remains searchable")]
    public async Task Execute_ClippedRegions_ShouldRetainTrueCoordinates()
    {
        await using var engine = GraphDatabaseEngine.Create("extent", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync(ddl + unit);
        foreach (int srid in new[] { 0, 7203, 9157 })
        {
            GraphPoint P(double x, double y) => GraphPoint.Create(srid, x, y, srid == 9157 ? 1 : null);
            foreach (double x in new[] { -8d, 0, 0.5, 1, 9 })
            {
                foreach (double y in new[] { -8d, 0, 0.5, 1, 9 })
                {
                    var values = new Dictionary<string, object?> { ["p"] = P(x, y), ["a"] = P(x - 0.1, y - 0.1), ["b"] = P(x + 0.1, y + 0.1) };
                    await session.ExecuteAsync("INSERT (:N {p:$p})", values);
                    foreach (string predicate in new[] { "n.p=$p", "point.distance(n.p,$p)<=0.1", "point.withinBBox(n.p,$a,$b)" })
                    {
                        (await RowsAsync(session, $"MATCH (n:N) WHERE {predicate} RETURN n.p", values)).Single()[0].ShouldBe(P(x, y));
                    }
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Inclusive distance covers rounded endpoints, cube seams and changing mean height")]
    public async Task Execute_ExactRadius_ShouldIncludeTheBoundary()
    {
        await using var engine = GraphDatabaseEngine.Create("boundary", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync(ddl);
        long k = 0;
        foreach (var (center, target) in new[]
        {
            // The rounded distance from -1e19 to 1 adds back to zero.
            (GraphPoint.Create(7203, -1e19, 0), GraphPoint.Create(7203, 1, 0)),
            (GraphPoint.Create(0, 0, 0), GraphPoint.Create(0, 2e6 / (1 << 30), 0)),
            (GraphPoint.Create(9157, 0, 0, 0), GraphPoint.Create(9157, 3, 4, 12)),
            (GraphPoint.Create(4326, 45, 35), GraphPoint.Create(4326, double.BitIncrement(45), 35)),
            (GraphPoint.Create(4326, 179.99, 0), GraphPoint.Create(4326, -179.99, 0)),
            (GraphPoint.Create(4326, 60, 89.9), GraphPoint.Create(4326, -120, 90)),
            (GraphPoint.Create(4979, 0, 0, 10), GraphPoint.Create(4979, 5, 5, 6000)),
            (GraphPoint.Create(4979, 0, 0, -6_378_100), GraphPoint.Create(4979, 15, 0, -6_378_104))
        })
        {
            var values = new Dictionary<string, object?> { ["q"] = center, ["p"] = target, ["k"] = ++k };
            await session.ExecuteAsync("INSERT (:N {p:$p,k:$k})", values);
            const string start = "LET r=point.distance($p,$q) MATCH (n:N) WHERE point.distance(n.p,$q)";
            const string end = "r AND n.k=$k RETURN n.k";
            (await RowsAsync(session, start + "<=" + end, values)).Single()[0].ShouldBe(k);
            (await RowsAsync(session, start + "<" + end, values)).ShouldBeEmpty();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Point tree contains only live versions under separate SRID prefixes")]
    public async Task Execute_Replacement_ShouldRemoveTheOldKey()
    {
        await using var engine = GraphDatabaseEngine.Create("versions", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:N {p:point({x:1,y:1})}),(:N {p:42}),(:N),(:Other {p:point({x:1,y:1})})");
        await session.ExecuteAsync(ddl);
        await Check(7203);
        await session.ExecuteAsync("MATCH (n:N) WHERE n.p=42 SET n.p=point({x:1,y:1,srid:0})");
        await Check(0, 7203);
        await session.ExecuteAsync("MATCH (n:N) SET n.p=point({longitude:0,latitude:0})");
        await Check(4326, 4326, 4326);
        await session.ExecuteAsync("MATCH (n:N) SET n.p='no'");
        await Check();
        await session.ExecuteAsync("MATCH (n:Other) SET n:N");
        await Check(7203);
        await session.ExecuteAsync("MATCH (n:Other) REMOVE n:N");
        await Check();
        await session.ExecuteAsync("MATCH (n:Other) SET n:N REMOVE n.p");
        await Check();

        async Task Check(params int[] expected)
        {
            var pin = await db.Coordinator.BeginSnapshotPinAsync();
            try
            {
                var index = db.Store.FindPointIndex("ix", pin.Snapshot)!;
                await using var cursor = index.OpenCursor(pin.Snapshot, IndexKeyRange.All);
                var keys = new List<int>();
                while (await cursor.MoveNextAsync(CancellationToken.None))
                {
                    cursor.CurrentKey.Length.ShouldBe(20);
                    keys.Add(BinaryPrimitives.ReadInt32BigEndian(cursor.CurrentKey.Encoded.Span));
                    db.Store.PostingElement(cursor.CurrentEntryReference, pin.Snapshot).ShouldNotBeNull();
                }
                keys.ShouldBe(expected);
            }
            finally { await db.Coordinator.RollbackAsync(pin); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Snapshot, own writes, purge and generation reuse agree for point seeks")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_PinnedAndCurrent_ShouldMaintainBothGenerations(bool edge)
    {
        await using var engine = GraphDatabaseEngine.Create("snapshots", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var writer = await db.CreateSessionAsync();
        await using var old = await db.CreateSessionAsync();
        string pattern = edge ? "MATCH ()-[n:R]->()" : "MATCH (n:N)";
        string build = edge ? "CREATE POINT INDEX ix FOR ()-[n:R]-() ON n.p" : ddl;
        string query = pattern + " WHERE n.p=point({x:1,y:0}) RETURN n.k";
        await writer.ExecuteAsync("FOR k IN [1,2] INSERT (:N {k:k,p:point({x:1,y:0}),q:0})-[:R {k:k,p:point({x:1,y:0}),q:0}]->(:B)");
        await writer.ExecuteAsync(build);
        await old.ExecuteAsync("BEGIN");
        await writer.ExecuteAsync(pattern + " WHERE n.k=1 SET n.p=point({longitude:1,latitude:0})");
        await writer.ExecuteAsync(pattern + " WHERE n.k=2 " + (edge ? "DELETE n" : "DETACH DELETE n"));
        (await RowsAsync(writer, query)).ShouldBeEmpty();
        db.Coordinator.RunVersionPurgePass(CancellationToken.None);
        (await RowsAsync(old, query)).Select(row => row[0]).ShouldBe([1L, 2L]);
        await writer.ExecuteAsync("DROP INDEX ix");
        await writer.ExecuteAsync(build + unit);
        db.Coordinator.RunVersionPurgePass(CancellationToken.None);
        (await RowsAsync(old, query)).Count.ShouldBe(2);
        await old.ExecuteAsync("ROLLBACK");
        db.Coordinator.RunVersionPurgePass(CancellationToken.None);
        (await RowsAsync(writer, query)).ShouldBeEmpty();
        await writer.ExecuteAsync("BEGIN");
        await writer.ExecuteAsync("SAVEPOINT saved");
        await writer.ExecuteAsync(pattern + " SET n.p=point({x:1,y:0})");
        (await RowsAsync(writer, query)).Count.ShouldBe(1);
        await writer.ExecuteAsync("ROLLBACK TO saved");
        (await RowsAsync(writer, query)).ShouldBeEmpty();
        await writer.ExecuteAsync("MATCH (n:N) DETACH DELETE n");
        (await RowsAsync(writer, pattern + " WHERE n.p=point({longitude:1,latitude:0}) RETURN n.k")).ShouldBeEmpty();
        await writer.ExecuteAsync("ROLLBACK");
        (await RowsAsync(writer, pattern + " WHERE n.p=point({longitude:1,latitude:0}) RETURN n.k")).Count.ShouldBe(1);

        await old.ExecuteAsync("BEGIN");
        await writer.ExecuteAsync("DROP INDEX ix");
        await writer.ExecuteAsync(build.Replace("n.p", "n.q", StringComparison.Ordinal));
        await old.ExecuteAsync(pattern + " SET n.p=point({x:1,y:0}), n.q=point({x:1,y:0})");
        (await RowsAsync(old, query)).Count.ShouldBe(1);
        await old.ExecuteAsync("COMMIT");
        (await RowsAsync(writer, query.Replace("n.p", "n.q", StringComparison.Ordinal))).Count.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Point build refusal precedes root allocation and releases the grant")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_BuildBudget_ShouldRefuseAtomically(bool work)
    {
        await using var engine = GraphDatabaseEngine.Create("budget", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("FOR k IN [" + string.Join(',', Enumerable.Range(1, 1000)) + "] INSERT (:N {p:point({x:k,y:1})})");
        bool allocated = false;
        db.Store.BeforeIndexRegistrationInsert = () => allocated = true;
        var request = GraphQueryRequest.FromGql(ddl, null, work ? new GraphQueryLimits { WorkUnits = 1500 }
            : new GraphQueryLimits { MemoryBytes = 64 * 1024 });
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(request, CancellationToken.None));
        failure.Diagnostics.ShouldContain(d => d.Code == (work ? "CG05004" : "CG05020"));
        allocated.ShouldBeFalse();
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES")).ShouldBeEmpty();
        await session.ExecuteAsync(ddl);
        allocated.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Interrupted point writes restore both versions")]
    [InlineData("point-insert")] [InlineData("point-delete")]
    public async Task Execute_FailedWrite_ShouldRestoreKeys(string boundary)
    {
        await using var engine = GraphDatabaseEngine.Create("atomic", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync(ddl);
        await session.ExecuteAsync("INSERT (:N {p:point({x:0,y:0})})");
        bool fired = false;
        db.Store.AfterTextIndexMutation = stage =>
        {
            if (stage == boundary) { fired = true; throw new InvalidOperationException("Interrupted point write"); }
        };
        try
        {
            await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("MATCH (n:N) SET n.p=point({x:4,y:5})"));
        }
        finally { db.Store.AfterTextIndexMutation = null; }
        fired.ShouldBeTrue();
        (await RowsAsync(session, "MATCH (n:N) WHERE n.p=point({x:0,y:0}) RETURN n.p")).Count.ShouldBe(1);
        (await RowsAsync(session, "MATCH (n:N) WHERE n.p=point({x:4,y:5}) RETURN n.p")).ShouldBeEmpty();
    }
}
