using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphPointSelectivityTests
{
    private readonly ITestOutputHelper _output;

    public GraphPointSelectivityTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Graph] - Point seeks visit a small fraction of each 20000-element population")]
    public async Task Execute_SmallRegion_ShouldReducePhysicalWork()
    {
        await using var engine = GraphDatabaseEngine.Create("visits", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        var random = new Random(53731);
        for (int start = 0; start < 20_000; start += 200)
        {
            var rows = Enumerable.Range(start, 200).Select(k =>
            {
                double x = k == 0 ? 0.5 : random.NextDouble(), y = k == 0 ? 0.5 : random.NextDouble();
                return new Dictionary<string, object?>
                {
                    ["k"] = (long)k,
                    ["a"] = GraphPoint.Create(7203, (x - 0.5) * 1_000_000, (y - 0.5) * 1_000_000),
                    ["b"] = GraphPoint.Create(7203, x, y),
                    ["c"] = GraphPoint.Create(4326, x * 360 - 180, y * 180 - 90)
                };
            }).ToArray();
            await session.ExecuteAsync("FOR v IN $rows INSERT (:N {k:v.k,a:v.a,b:v.b,c:v.c})-[:R {k:v.k,a:v.a,b:v.b,c:v.c}]->(:B)",
                new Dictionary<string, object?> { ["rows"] = rows });
        }
        foreach (var (field, point, radius, options) in new[]
        {
            ("a", GraphPoint.Create(7203, 0, 0), 2000d, ""),
            ("b", GraphPoint.Create(7203, 0.5, 0.5), 0.002, " OPTIONS {cartesianMin:[0,0],cartesianMax:[1,1]}"),
            ("c", GraphPoint.Create(4326, 0, 0), 30000d, "")
        })
        {
            foreach (var pattern in new[] { "(n:N)", "()-[n:R]->()" })
            {
                var parameters = new Dictionary<string, object?> { ["p"] = point, ["r"] = radius };
                string query = $"MATCH {pattern} WHERE point.distance(n.{field},$p)<=$r RETURN n.k";
                var before = await RowsAsync(session, query, parameters);
                long scan = session.LastStatementMetrics!.Physical;
                await session.ExecuteAsync($"CREATE POINT INDEX ix FOR {pattern} ON n.{field}" + options);
                var after = await RowsAsync(session, query, parameters);
                long seek = session.LastStatementMetrics!.Physical;
                _output.WriteLine($"{field} {pattern} scan={scan} seek={seek} hits={after.Count}");
                after.Select(row => row[0]).ShouldBe(before.Select(row => row[0]));
                after.ShouldNotBeEmpty();
                scan.ShouldBeGreaterThanOrEqualTo(20_000L);
                seek.ShouldBeLessThan(scan / 100);
                await session.ExecuteAsync("DROP INDEX ix");
            }
        }
    }
}
