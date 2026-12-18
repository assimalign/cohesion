using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

public sealed class GraphTypedWireTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Point seeks accept parameters and return Float64 distances")]
    [InlineData(false)] [InlineData(true)]
    public async Task QueryAsync_PointIndex_ShouldReadDistance(bool tcp)
    {
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        var token = harness.Token;
        await connection.ExecuteAsync("INSERT (:N {p:point({x:3,y:4})})-[:R {p:point({x:3,y:4})}]->(:B)", cancellationToken: token);
        var parameters = new Dictionary<string, object?> { ["q"] = GraphPoint.Create(7203, 0, 0) };
        foreach (var pattern in new[] { "(n:N)", "()-[n:R]->()" })
        {
            await connection.ExecuteAsync($"CREATE POINT INDEX ix FOR {pattern} ON (n.p)", cancellationToken: token);
            var rows = await connection.QueryAsync($"MATCH {pattern} WHERE point.distance(n.p,$q)<=5 RETURN point.distance($q,n.p),point.withinBBox(n.p,$q,n.p)", parameters, token);
            rows.Columns.Select(column => column.Type).ShouldBe([DatabaseType.Float64, DatabaseType.Boolean]);
            var row = rows.ShouldHaveSingleItem();
            row[0].ShouldBe(5d);
            row[1].ShouldBe(true);
            await connection.ExecuteAsync("DROP INDEX ix", cancellationToken: token);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Every point reference and vector dimension crosses parameters, rows, maps and paths")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_TypedProperties_ShouldRoundTrip(bool tcp)
    {
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        var token = harness.Token;
        int[] dimensions = [1, 2, 16, 1536, 2000, 16000];
        GraphPoint[] points =
        [
            GraphPoint.Create(0, -1, -2), GraphPoint.Create(0, 1, 2, 3),
            GraphPoint.Create(4326, 12.5, 13), GraphPoint.Create(4979, -3, 7.5, 11),
            GraphPoint.Create(7203, -17, 250), GraphPoint.Create(9157, 2, 0, -17.25)
        ];
        for (int i = 0; i < points.Length; i++)
        {
            var vector = DatabaseVector.Create(Enumerable.Range(0, dimensions[i]).Select(j => 1.5f - j).ToArray());
            var point = points[i];
            var parameters = new Dictionary<string, object?> { ["p"] = point, ["v"] = vector };
            await connection.ExecuteAsync("INSERT (:A {p:$p,v:$v})-[:R {p:$p,v:$v}]->(:B)", parameters, token);

            var rows = await connection.QueryAsync("MATCH (a:A)-[r:R]->(:B) RETURN a.p,r.v,r.p.srid,a.p.z,[r.p,a.v],{p:$p,v:$v}", parameters, token);
            var row = rows.ShouldHaveSingleItem();
            row[0].ShouldBe(point);
            row[1].ShouldBe(vector);
            row[2].ShouldBe((long)point.Srid);
            row[3].ShouldBe(point.Z);
            row[4].ShouldBeOfType<object?[]>().ShouldBe(new object?[] { point, vector });
            var map = row[5].ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>();
            map!["p"].ShouldBe(point);
            map["v"].ShouldBe(vector);

            int paths = 0;
            await foreach (var path in connection.QueryPathsAsync("MATCH p=(a:A)-[:R]->(:B) RETURN p", cancellationToken: token))
            {
                paths++;
                path.Nodes[0].Properties["p"].ShouldBe(point);
                path.Nodes[0].Properties["v"].ShouldBe(vector);
                path.Relationships[0].Properties["p"].ShouldBe(point);
                path.Relationships[0].Properties["v"].ShouldBe(vector);
            }
            paths.ShouldBe(1);
            await connection.ExecuteAsync("MATCH (n) DETACH DELETE n", cancellationToken: token);
        }
        var result = await connection.QueryAsync("RETURN point({x:1,y:2}),vector([3,4])", cancellationToken: token);
        result.Columns.Select(column => column.Type).ShouldBe([DatabaseType.Geometry, DatabaseType.Vector]);
        result.Single()[0].ShouldBe(GraphPoint.Create(7203, 1, 2));
        result.Single()[1].ShouldBe(DatabaseVector.Create([3,4]));
        var nulls = await connection.QueryAsync("RETURN point(NULL),vector(NULL)", cancellationToken: token);
        nulls.Single()[0].ShouldBeNull();
        nulls.Single()[1].ShouldBeNull();
        var empty = await connection.QueryAsync("MATCH (a:A) RETURN point({x:1,y:2}),vector([3])", cancellationToken: token);
        empty.ShouldBeEmpty();
    }
}
