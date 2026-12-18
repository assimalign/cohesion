using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Documents.Tests.DocumentGeoOracle;

namespace Assimalign.Cohesion.Database.Documents.Client.Tests;

public sealed class DocumentGeoWireTests
{
    private static byte[] Content(string shape) => Encoding.UTF8.GetBytes("{\"p\":" + shape + "}");

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - GEO boundaries and snapshots survive multi-cell updates and deletes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_GeoSnapshot_ShouldRetainBothShapes(bool tcp)
    {
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        var token = harness.Token;
        await using var reader = await harness.Client.ConnectAsync(token);
        await reader.CreateCollectionAsync("items", token);
        await reader.ExecuteAsync(Create, cancellationToken: token);
        await reader.PutAsync("items", "line", Content(Line), cancellationToken: token);
        await reader.PutAsync("items", "cap", Content(North), cancellationToken: token);
        await reader.PutAsync("items", "vertex", Content(Origin), cancellationToken: token);
        await reader.PutAsync("items", "edge", Content("""{"type":"Point","coordinates":[5,0]}"""), cancellationToken: token);
        const string covered = "SELECT META().id FROM items WHERE GEO_WITHIN(p,{type:'Polygon',coordinates:[[[0,0],[10,0],[0,10],[0,0]]]})";
        const string atLine = "SELECT META().id FROM items WHERE GEO_WITHIN_DISTANCE(p,{type:'Point',coordinates:[179,10]},0)";
        const string atPole = "SELECT META().id FROM items WHERE GEO_INTERSECTS(p,{type:'Point',coordinates:[0,90]})";
        const string nearest = "SELECT META().id FROM items ORDER BY GEO_DISTANCE(p,{type:'Point',coordinates:[179,10]}) LIMIT 1";
        (await reader.QueryAsync(covered, cancellationToken: token)).Select(row => row.GetString(0)).ShouldBe(["edge", "vertex"]);
        await reader.ExecuteAsync("BEGIN TRANSACTION ISOLATION LEVEL SNAPSHOT", cancellationToken: token);
        (await reader.QueryAsync(nearest, cancellationToken: token)).Single().GetString(0).ShouldBe("line");

        await using var writer = await harness.Database.CreateSessionAsync();
        await writer.ExecuteAsync("UPDATE items SET p={type:'Point',coordinates:[12,23]} WHERE META().id='line'", cancellationToken: token);
        await writer.ExecuteAsync("DELETE FROM items WHERE META().id='cap'", cancellationToken: token);
        (await reader.QueryAsync(atLine, cancellationToken: token)).Single().GetString(0).ShouldBe("line");
        (await reader.QueryAsync(atPole, cancellationToken: token)).Single().GetString(0).ShouldBe("cap");
        (await reader.QueryAsync(nearest, cancellationToken: token)).Single().GetString(0).ShouldBe("line");
        await reader.ExecuteAsync("COMMIT", cancellationToken: token);
        (await reader.QueryAsync(atLine, cancellationToken: token)).ShouldBeEmpty();
        (await reader.QueryAsync(atPole, cancellationToken: token)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - GEO build and maintenance grants refuse without changing the row")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_GeoBudget_ShouldPreserveDiagnosticsAndValue(bool tcp)
    {
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp,
            configureEngine: builder => builder.Options.StatementMemoryBudget = 256 * 1024);
        var token = harness.Token;
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.CreateCollectionAsync("items", token);
        var large = Content("{\"type\":\"LineString\",\"coordinates\":[" +
            string.Join(',', Enumerable.Repeat("[1,0],[2,0]", 250)) + "]}");
        await connection.PutAsync("items", "a", large, cancellationToken: token);
        var build = await Should.ThrowAsync<DocumentClientException>(async () =>
            await connection.ExecuteAsync(Create, cancellationToken: token));
        build.Diagnostics.First().Code.ShouldBe("CD05018");

        await connection.PutAsync("items", "a", Content(Origin), cancellationToken: token);
        await connection.ExecuteAsync(Create, cancellationToken: token);
        var update = await Should.ThrowAsync<DocumentClientException>(async () =>
            await connection.PutAsync("items", "a", large, cancellationToken: token));
        update.Diagnostics.First().Code.ShouldBe("CD05018");
        var rows = await connection.QueryAsync("SELECT META().id FROM items WHERE GEO_WITHIN_DISTANCE(p," + Origin + ",0)",
            cancellationToken: token);
        rows.Single().GetString(0).ShouldBe("a");
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - InMemory and TCP return the oracle's GEO rows and diagnostics")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_GeoIndex_ShouldMatchSphericalScan(bool tcp)
    {
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        var token = harness.Token;
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.CreateCollectionAsync("items", token);
        var invalid = await Should.ThrowAsync<DocumentClientException>(async () =>
            await connection.QueryAsync("SELECT GEO_DISTANCE(p,{type:'Point',coordinates:[0,91]}) FROM items", cancellationToken: token));
        invalid.Diagnostics.First().Code.ShouldBe("CD02034");
        foreach (var (id, content) in InputRows())
        { await connection.PutAsync("items", id, content, cancellationToken: token); }
        await connection.ExecuteAsync(Create, cancellationToken: token);
        foreach (string query in Queries(false))
        {
            using var json = JsonDocument.Parse(query);
            var parameters = Parameters(json.RootElement);
            var points = new Dictionary<string, double>();
            foreach (var (sql, expected) in Cases(query, points))
            {
                var rows = await connection.QueryAsync(sql, parameters, token);
                if (sql == Project)
                {
                    rows.Select(row => (row.GetString(0)!, (decimal?)row.GetValue(1), (bool?)row.GetValue(2),
                        (bool?)row.GetValue(3), (bool?)row.GetValue(4))).ToArray().ShouldBe(expected, query);
                    foreach (var row in rows)
                    { CheckPoint(points, row.GetString(0)!, (decimal?)row.GetValue(1), (bool?)row.GetValue(4)); }
                }
                else
                {
                    rows.Select(row => (row.GetString(0)!, (decimal?)row.GetValue(1))).ShouldBe(
                        expected.Select(row => (row.Id, row.Distance)), sql + " " + query);
                }
            }
        }

        const string near = "SELECT META().id FROM items ORDER BY GEO_DISTANCE(p,{type:'Point',coordinates:[0,0]}) NULLS LAST LIMIT 9 OFFSET 1";
        var original = await connection.QueryAsync(near, cancellationToken: token);
        await connection.ExecuteAsync("BEGIN TRANSACTION ISOLATION LEVEL SNAPSHOT", cancellationToken: token);
        await connection.ExecuteAsync("SAVEPOINT keep", cancellationToken: token);
        await connection.ExecuteAsync("UPDATE items SET p=null WHERE GEO_INTERSECTS(p,{type:'Point',coordinates:[0,0]})", cancellationToken: token);
        await connection.ExecuteAsync("ROLLBACK TO keep", cancellationToken: token);
        await CheckPageAsync();
        await connection.ExecuteAsync("DELETE FROM items WHERE META().id='013'", cancellationToken: token);
        await connection.ExecuteAsync("ROLLBACK", cancellationToken: token);
        await connection.ExecuteAsync(Drop, cancellationToken: token);
        await CheckPageAsync();

        async Task CheckPageAsync()
        {
            var rows = await connection.QueryAsync(near, cancellationToken: token);
            rows.Select(row => row.GetString(0)).ShouldBe(original.Select(row => row.GetString(0)));
        }
    }
}
