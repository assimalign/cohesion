using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphPointDifferentialTests
{
    private const int groups = 2_000;
    private const int members = 10;
    private const string insert =
        "FOR v IN $rows INSERT (:Source:N {k:v.k,zone:v.zone,p:v.p})-[:R {k:v.k,p:v.p}]->(:Sink)";

    [Fact(DisplayName = "Cohesion Test [Graph] - Seeded point seeks agree with scalar evaluation before and after writes and recovery")]
    public async Task Execute_PointPredicates_ShouldMatchScalarEvaluation()
    {
        var options = GraphTextIndexTests.Quiet();
        options.StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("points", options);
        var indexed = await engine.CreateDatabaseAsync("indexed");
        var reference = await engine.CreateDatabaseAsync("reference");
        var left = await indexed.CreateSessionAsync();
        var right = await reference.CreateSessionAsync();
        var points = Populate();
        foreach (var session in new[] { left, right })
        {
            // A larger source population keeps the relationship type cheaper than the source label.
            // Both ranges are too long to count, so the difference is larger than the error of an estimate.
            await session.ExecuteAsync("FOR k IN $keys INSERT (:Source)",
                new Dictionary<string, object?> { ["keys"] = Enumerable.Range(0, 10_000).ToArray() });
            foreach (var chunk in Enumerable.Range(0, points.Count).Chunk(200))
            {
                var rows = chunk.Select(k => new Dictionary<string, object?>
                { ["k"] = (long)k, ["zone"] = (long)(k / members), ["p"] = points[k] }).ToArray();
                await session.ExecuteAsync(insert, new Dictionary<string, object?> { ["rows"] = rows });
            }
            // Mix every non-point kind into a zone for each SRID. Keep the
            // element keys distinct from the seeded points and later inserts.
            int key = 40_000;
            foreach (string field in new[] { ",p:'other'", ",p:42", ",p:false", ",p:vector([1,2])", "" })
            {
                await session.ExecuteAsync($"FOR z IN [0,1,2,3,4] INSERT (:Source:N {{k:{key}+z,zone:z{field}}})-[:R {{k:{key}+z{field}}}]->(:Sink)");
                key += 5;
            }
            await session.ExecuteAsync("INSERT (:A {p:point({x:0,y:0})})-[:B {p:point({x:0,y:0})}]->(:Sink)");
        }
        await left.ExecuteAsync("CREATE POINT INDEX nodes FOR (n:N) ON n.p");
        await left.ExecuteAsync("CREATE POINT INDEX edges FOR ()-[r:R]-() ON r.p");
        await left.ExecuteAsync("CREATE POINT INDEX smallNodes FOR (n:A) ON n.p");
        await left.ExecuteAsync("CREATE POINT INDEX smallEdges FOR ()-[r:B]-() ON r.p");
        // The reference can narrow a zone by scalar equality only. The spatial
        // database must search the full population and apply zone as a residual.
        await right.ExecuteAsync("CREATE INDEX byNode FOR (n:N) ON (n.zone)");
        await right.ExecuteAsync("CREATE INDEX bySource FOR (n:Source) ON (n.zone)");
        await CompareAsync(left, right, points);
        foreach (var session in new[] { left, right }) { await ChurnAsync(session); }
        await CompareAsync(left, right, points);
        await left.DisposeAsync();
        await right.DisposeAsync();
        await indexed.DisposeAsync();
        await reference.DisposeAsync();
        await using var restored = await engine.OpenDatabaseAsync("indexed");
        await using var baseline = await engine.OpenDatabaseAsync("reference");
        await using var reader = await restored.CreateSessionAsync();
        await using var oracle = await baseline.CreateSessionAsync();
        await CompareAsync(reader, oracle, points);
    }

    private static GraphPoint Point(int srid, double x, double y, double z = 0)
        => GraphPoint.Create(srid, x, y, srid is 4979 or 9157 ? z : null);

    private static List<GraphPoint> Populate()
    {
        var random = new Random(8713);
        int[] systems = [0, 7203, 9157, 4326, 4979];
        var points = new List<GraphPoint>();
        for (int i = 0; i < groups; i++)
        {
            int srid = systems[i % systems.Length];
            bool globe = srid is 4326 or 4979;
            double scale = globe ? 0.01 : 100;
            double x = (random.NextDouble() - 0.5) * (globe ? 359 : 2_100_000);
            double y = (random.NextDouble() - 0.5) * (globe ? 179 : 2_100_000);
            double z = random.Next(-200, 4000);
            var center = Point(srid, x, y, z);
            points.Add(center);
            points.Add(center);
            points.Add(Point(srid, x, y, z + 10));
            points.Add(Point(srid, double.BitIncrement(x), double.BitDecrement(y), z));
            for (int j = 4; j < members; j++)
            {
                points.Add(Point(srid, x + (random.NextDouble() - 0.5) * scale,
                    y + (random.NextDouble() - 0.5) * scale, z + random.Next(-5, 6)));
            }
        }
        foreach (int srid in systems)
        {
            double[] xs = srid is 4326 or 4979 ? [-180, -179.999999, 0, 179.999999, 180]
                : [-2e6, -1e6, 0, 2e6 / (1 << 30), 1e6, 2e6];
            double[] ys = srid is 4326 or 4979 ? [-90, 0, 90] : xs;
            foreach (double x in xs)
            {
                foreach (double y in ys) { points.Add(Point(srid, x, y)); }
            }
        }
        points.Add(Point(4979, 90, 30, -6_378_140));
        return points;
    }

    private static async Task ChurnAsync(GraphDatabaseSession session)
    {
        const string pair = "MATCH (n:Source)-[r:R]->(b:Sink) WHERE ";
        await session.ExecuteAsync("BEGIN");
        await session.ExecuteAsync(pair + "n.k<100 SET n.p=point({longitude:180,latitude:0}),r.p=point({x:0,y:0})");
        await session.ExecuteAsync(pair + "n.k>=100 AND n.k<140 REMOVE n:N");
        await session.ExecuteAsync(pair + "n.k>=120 AND n.k<140 SET n:N");
        await session.ExecuteAsync(pair + "n.k>=140 AND n.k<160 DETACH DELETE n,b");
        await session.ExecuteAsync(pair + "n.k>=160 AND n.k<180 REMOVE n.p,r.p");
        await session.ExecuteAsync("SAVEPOINT keep");
        await session.ExecuteAsync(pair + "n.k>=180 AND n.k<250 DETACH DELETE n,b");
        await session.ExecuteAsync("ROLLBACK TO keep");
        await session.ExecuteAsync("FOR k IN [30000,30001] INSERT (:Source:N {k:k,zone:0,p:point({x:0,y:0})})-[:R {k:k,p:point({longitude:180,latitude:0})}]->(:Sink)");
        await session.ExecuteAsync("COMMIT");
        await session.ExecuteAsync("BEGIN");
        await session.ExecuteAsync(pair + "n.k>=250 AND n.k<300 SET n.p=point({x:5,y:5}),r.p=point({x:5,y:5})");
        await session.ExecuteAsync("ROLLBACK");
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "INSERT (:Source:N {p:point({x:0,y:0})})-[:R {p:point({x:0,y:0}),bad:$half,worse:$half}]->(:Sink)",
            new Dictionary<string, object?> { ["half"] = GraphStatements.HalfElement }));
        failure.Diagnostics.ShouldContain(item => item.Code == "CG02009");
    }

    private static async Task CompareAsync(GraphDatabaseSession indexed, GraphDatabaseSession reference, List<GraphPoint> points)
    {
        foreach (bool edge in new[] { false, true })
        {
            var random = new Random(3211);
            string local = edge ? "MATCH (s:Source)-[n:R]->() WHERE s.zone=$zone AND " : "MATCH (n:N) WHERE n.zone=$zone AND ";
            string all = edge ? "MATCH ()-[n:R]->() WHERE " : "MATCH (n:N) WHERE ";
            var values = new Dictionary<string, object?>();
            async Task Check(string pattern, string predicate, bool explain = false)
            {
                string query = pattern + predicate + " RETURN n.k";
                if (explain)
                {
                    (await RowsAsync(indexed, "EXPLAIN " + query, values)).ShouldContain(r => Equals(r[2], "PointIndexSeek"));
                    (await RowsAsync(reference, "EXPLAIN " + query, values)).ShouldNotContain(r => Equals(r[2], "PointIndexSeek"));
                }
                var expected = await RowsAsync(reference, query, values);
                var actual = await RowsAsync(indexed, query, values);
                actual.Select(row => (long)row[0]!).Order().ShouldBe(expected.Select(row => (long)row[0]!).Order(),
                    query + " zone=" + values["zone"]);
            }

            async Task Refuse(string predicate, string code)
            {
                string query = all + predicate + " RETURN n.k";
                foreach (var session in new[] { reference, indexed })
                {
                    var error = await Should.ThrowAsync<DatabaseException>(async () => await RowsAsync(session, query, values));
                    error.Diagnostics.Select(d => d.Code).ShouldBe(new[] { code }, query);
                }
            }

            for (int i = 0; i < groups; i++)
            {
                var center = points[i * members];
                bool globe = center.Srid is 4326 or 4979;
                double d = random.NextDouble() * (globe ? 0.005 : 50);
                double z = center.Z ?? 0;
                values["zone"] = (long)i;
                values["q"] = center;
                values["r"] = (i % 13) switch { 0 => 0d, 1 => 1e-12, 2 => 10d, _ => globe ? d * 100_000 : d };
                values["lo"] = Point(center.Srid, center.X - d, center.Y - d, z - 5);
                values["hi"] = Point(center.Srid, center.X + d, center.Y + (i % 17 == 0 ? -2 * d : d), z + 5);
                await Check(local, "point.distance(n.p,$q)<$r", i == 0);
                await Check(local, "$r>=point.distance($q,n.p)", i == 0);
                await Check(local, "point.withinBBox(n.p,$lo,$hi)", i == 0);
                await Check(local, "n.p=$q", i == 0);
            }

            // Probe the mixed population without a zone filter, including
            // predicates where the point index cannot narrow the search.
            values["q"] = Point(7203, 0, 0);
            values["lo"] = Point(7203, -5, -5);
            values["hi"] = Point(7203, 5, 5);
            values["bad"] = "other";
            await Check(all, "point.distance(n.p,$q)<=5", true);
            await Check(all, "5>=point.distance($q,n.p)", true);
            await Check(all, "point.withinBBox(n.p,$lo,$hi)", true);
            await Check(all, "n.p=$q", true);
            await Check(all, "n.p=$bad");
            await Check(all, "point.distance(n.p,$q)<=5 OR n.k=40000");
            await Check(all, "NOT point.withinBBox(n.p,$lo,$hi)");
            await Check(all, "point.distance($q,n.p)>5");
            await Check(all, "point.distance(n.p,n.p)<=0");
            await Check(all, "point.distance(n.p,$q)<=$bad");
            await Refuse("point.distance(n.p,$q)<=vector([1,2])", "CG02013");
            await Refuse("point.distance(n.p,$bad)<=5", "CG03003");
            await Refuse("5>=point.distance($bad,n.p)", "CG03003");
            await Refuse("point.withinBBox(n.p,$bad,$hi)", "CG03003");
            await Refuse("point.withinBBox(n.p,$lo,$bad)", "CG03003");
            await Refuse("point.distance(n.p,42)<5", "CG03003");
            await Refuse("point.withinBBox(n.p,$lo,false)", "CG03003");

            // No additional predicate on boundary, fallback or absent-SRID probes.
            foreach (int srid in new[] { 0, 7203, 9157, 4326, 4979 })
            {
                bool globe = srid is 4326 or 4979;
                values["q"] = Point(srid, globe ? 180 : 0, 0);
                values["r"] = 0d;
                await Check(all, "n.p=$q");
                await Check(all, "point.distance(n.p,$q)<=$r");
                values["lo"] = Point(srid, globe ? 179 : -2e6, globe ? -90 : -2e6, -1);
                values["hi"] = Point(srid, globe ? -179 : 2e6, globe ? 90 : 2e6, 1);
                await Check(all, "point.withinBBox(n.p,$lo,$hi)");
                if (!globe) { continue; }
                values["q"] = Point(srid, 0, -90);
                values["r"] = 12_000_000d;
                await Check(all, "point.distance(n.p,$q)<$r");
                values["q"] = Point(srid, 0, 90);
                values["lo"] = Point(srid, 179, 89);
                await Check(all, "point.withinBBox(n.p,$lo,$hi)");
                values["r"] = 1e-7;
                await Check(all, "point.distance(n.p,$q)<=$r");
            }
            values["q"] = Point(4979, -90, 0, -6_378_140);
            await Check(all, "point.distance(n.p,$q)<=0");
            string missing = edge ? "MATCH ()-[n:B]->() WHERE " : "MATCH (n:A) WHERE ";
            await Check(missing, "n.p=$q", true);
            await Check(missing, "point.distance(n.p,$q)<1");
            await Check(missing, "point.withinBBox(n.p,$lo,$hi)");
        }
    }
}
