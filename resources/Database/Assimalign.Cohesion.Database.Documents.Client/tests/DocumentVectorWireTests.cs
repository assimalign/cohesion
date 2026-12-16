using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests;

namespace Assimalign.Cohesion.Database.Documents.Client.Tests;

public sealed class DocumentVectorWireTests
{
    [Theory(DisplayName = "Cohesion Test [Documents.Client] - Vector diagnostics, snapshot reads and exact fallbacks survive the wire")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_VectorSnapshot_ShouldPreserveNeighborsAndDiagnostics(bool tcp)
    {
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        var token = harness.Token;
        await using var reader = await harness.Client.ConnectAsync(token);
        await reader.CreateCollectionAsync("items", token);
        await reader.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{v:[1]}),('b',{v:[2]}),('c',{v:[3]})",
            cancellationToken: token);
        foreach (var (sql, code) in new[]
        {
            ("CREATE VECTOR INDEX ix ON items (v VECTOR) WITH {\"dimension\":1,\"description\":\"IVF8,SQ4\"}", "CD02029"),
            ("CREATE INDEX ix ON items (v VECTOR)", "CD03029"),
            ("SELECT ANN_DISTANCE(d.v,@q,'L2',4) FROM items d", "CD00006"),
            ("SELECT KNN_DISTANCE(d.v,@q,'L2') FROM items d", "CD02008")
        })
        {
            var error = await Should.ThrowAsync<DocumentClientException>(async () =>
                await reader.QueryAsync(sql, new Dictionary<string, object?> { ["q"] = "AACAPw==" }, token));
            error.Diagnostics.First().Code.ShouldBe(code);
            reader.IsOpen.ShouldBeTrue();
        }

        await reader.ExecuteAsync("CREATE VECTOR INDEX ix ON items (v VECTOR) WITH {\"dimension\":1}", cancellationToken: token);
        const string nearest = "SELECT META(d).id FROM items d ORDER BY ANN_DISTANCE(d.v,[0],'L2_SQUARED') LIMIT 2";
        await reader.ExecuteAsync("BEGIN TRANSACTION ISOLATION LEVEL SNAPSHOT", cancellationToken: token);
        (await reader.QueryAsync(nearest, cancellationToken: token)).Select(row => row.GetString(0)).ShouldBe(["a","b"]);
        await using var writer = await harness.Database.CreateSessionAsync();
        await writer.ExecuteAsync("UPDATE items SET v=[9] WHERE META().id='a'", cancellationToken: token);
        await writer.ExecuteAsync("DELETE FROM items WHERE META().id='b'", cancellationToken: token);
        (await reader.QueryAsync(nearest, cancellationToken: token)).Select(row => row.GetString(0)).ShouldBe(["a","b"]);
        await reader.ExecuteAsync("COMMIT", cancellationToken: token);
        (await reader.QueryAsync(nearest, cancellationToken: token)).Select(row => row.GetString(0)).ShouldBe(["c","a"]);
        (await reader.QueryAsync(nearest.Replace("[0]", "[0,0]"), cancellationToken: token))
            .Select(row => row.GetString(0)).ShouldBe(["a","c"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - Array parameters, filters, NULL pages and rollback agree with brute force on both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_VectorPage_ShouldMatchOracle(bool tcp)
    {
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        var token = harness.Token;
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.CreateCollectionAsync("items", token);
        var oracle = new DocumentVectorOracle();
        for (int i = 0; i < 130; i++)
        {
            string id = i.ToString("D3");
            string json = i switch
            {
                0 => "{\"bucket\":0}",
                1 => "{\"bucket\":0,\"v\":[1]}",
                2 => "{\"bucket\":0,\"v\":[true,3]}",
                _ => $"{{\"bucket\":{i % 10},\"v\":[{i},1]}}"
            };
            await connection.PutAsync("items", id, Encoding.UTF8.GetBytes(json), cancellationToken: token);
            oracle.Put(id, json);
        }
        using var target = JsonDocument.Parse("[5.25,1]");
        var parameters = new Dictionary<string, object?> { ["q"] = target.RootElement };
        foreach (string metric in new[] { "DOT", "COSINE", "L2", "L2_SQUARED" })
        {
            await connection.ExecuteAsync($"CREATE VECTOR INDEX ix ON items (v VECTOR) WITH {{\"dimension\":2,\"similarity\":\"{metric}\"}}",
                cancellationToken: token);
            string sql = $"SELECT META(d).id AS id, KNN_DISTANCE(d.v,@q,'{metric}') AS dist FROM items d " +
                $"WHERE d.bucket < 1 ORDER BY ANN_DISTANCE(d.v,@q,\"{metric}\") ASC LIMIT 10 OFFSET 1";
            var expected = oracle.Rank(target.RootElement, metric, 1).Skip(1).Take(10).ToArray();

            await CheckAsync();
            await connection.ExecuteAsync("BEGIN", cancellationToken: token);
            await connection.ExecuteAsync("SAVEPOINT original", cancellationToken: token);
            await connection.ExecuteAsync("UPDATE items SET v=[7,8] WHERE META().id='000'", cancellationToken: token);
            await connection.ExecuteAsync("DELETE FROM items WHERE META().id='001'", cancellationToken: token);
            var changed = await connection.QueryAsync(sql, parameters, token);
            changed.Count.ShouldBe(10);
            changed[0].IsNull(1).ShouldBeFalse();
            await connection.ExecuteAsync("ROLLBACK TO original", cancellationToken: token);
            await CheckAsync();
            await connection.ExecuteAsync("ROLLBACK", cancellationToken: token);
            await connection.ExecuteAsync("DROP VECTOR INDEX ix ON items", cancellationToken: token);
            await CheckAsync();

            async Task CheckAsync()
            {
                var rows = await connection.QueryAsync(sql, parameters, token);
                rows.Select(row => (row.GetString(0)!, (decimal?)row.GetValue(1))).ShouldBe(expected);
                rows[0].IsMissing(1).ShouldBeFalse();
                rows[0].IsNull(1).ShouldBeTrue();
            }
        }
    }
}
