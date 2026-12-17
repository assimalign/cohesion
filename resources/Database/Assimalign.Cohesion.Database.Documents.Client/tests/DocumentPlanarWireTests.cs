using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests;

using static Assimalign.Cohesion.Database.Documents.Tests.DocumentPlanarOracle;

namespace Assimalign.Cohesion.Database.Documents.Client.Tests;

public sealed class DocumentPlanarWireTests
{
    [Theory(DisplayName = "Cohesion Test [Documents.Client] - Planar parameters, exact ranking and transactional refusals agree on both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_PlanarIndex_ShouldMatchOracle(bool tcp)
    {
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        var token = harness.Token;
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.CreateCollectionAsync("items", token);
        var oracle = new DocumentPlanarOracle();
        for (int i = 0; i < 150; i++)
        {
            string id = i.ToString("D3");
            await connection.PutAsync("items", id, Encoding.UTF8.GetBytes(oracle.Put(id, i)), cancellationToken: token);
        }
        using var args = JsonDocument.Parse("""
            {"q":[0,0],"a":[-16,-16],"b":[16,16],"poly":[[-24,-16],[24,-16],[24,16],[0,0],[-24,16]]}
            """);
        var parameters = args.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
        parameters["r"] = 20m;
        await connection.ExecuteAsync(Custom, cancellationToken: token);
        var error = await Should.ThrowAsync<DocumentClientException>(async () =>
            await connection.PutAsync("items", "000", """{"p":[1,128]}"""u8.ToArray(), cancellationToken: token));
        error.Diagnostics.First().Code.ShouldBe("CD02032");
        var invalid = await Should.ThrowAsync<DocumentClientException>(async () =>
            await connection.QueryAsync("SELECT PLANAR_DISTANCE(p,[0]) FROM items", cancellationToken: token));
        invalid.Diagnostics.First().Code.ShouldBe("CD02033");
        foreach (var (predicate, expression) in new[]
        {
            (Box, "PLANAR_WITHIN_BOX(d.p,@a,@b)"),
            (Circle, "PLANAR_WITHIN_CIRCLE(d.p,@q,@r)"),
            (Polygon, "PLANAR_WITHIN_POLYGON(d.p,@poly)")
        })
        {
            var rows = await connection.QueryAsync(Nearest + " WHERE " + expression, parameters, token);
            rows.Select(row => (row.GetString(0)!, (decimal?)row.GetValue(1))).ShouldBe(oracle.Page(predicate));
            var page = await connection.QueryAsync(Nearest + " WHERE " + expression + " AND d.bucket<8" +
                Order + " LIMIT 5 OFFSET 1", parameters, token);
            page.Select(row => (row.GetString(0)!, (decimal?)row.GetValue(1)))
                .ShouldBe(oracle.Page(predicate, 8, true, false, 1, 5));
        }

        await CheckAsync();
        await connection.ExecuteAsync("BEGIN TRANSACTION ISOLATION LEVEL SNAPSHOT", cancellationToken: token);
        await connection.ExecuteAsync("SAVEPOINT keep", cancellationToken: token);
        await connection.ExecuteAsync("UPDATE items SET p=[1,2] WHERE META().id='000'", cancellationToken: token);
        await connection.ExecuteAsync("DELETE FROM items WHERE META().id='001'", cancellationToken: token);
        await connection.ExecuteAsync("ROLLBACK TO keep", cancellationToken: token);
        await CheckAsync();
        await connection.ExecuteAsync("ROLLBACK", cancellationToken: token);
        await connection.ExecuteAsync("DROP INDEX points ON items", cancellationToken: token);
        await CheckAsync();

        async Task CheckAsync()
        {
            foreach (bool last in new[] { false, true })
            {
                var rows = await connection.QueryAsync(Nearest + Order + (last ? " NULLS LAST" : "") +
                    " LIMIT 20 OFFSET 3", parameters, token);
                rows.Select(row => (row.GetString(0)!, (decimal?)row.GetValue(1)))
                    .ShouldBe(oracle.Page(ordered: true, last: last, offset: 3, count: 20));
            }
        }
    }
}
