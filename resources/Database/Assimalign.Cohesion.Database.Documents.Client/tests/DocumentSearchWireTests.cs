using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Client.Tests;

public sealed class DocumentSearchWireTests
{
    [Theory(DisplayName = "Cohesion Test [Documents.Client] - Parameterized search returns numeric relevance over both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_SearchParameter_ShouldReturnRank(bool tcp)
    {
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.CreateCollectionAsync("items", harness.Token);
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        foreach (var (id, json) in new (string, string)[]
        {
            ("a", """{"t":"Blue BLUE"}"""), ("b", """{"t":"green"}"""), ("c", """{"t":["red","blue"]}"""),
        })
        {
            await connection.PutAsync("items", id, Encoding.UTF8.GetBytes(json), cancellationToken: harness.Token);
            oracle.Put(id, json);
        }
        await connection.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS", cancellationToken: harness.Token);

        var rows = await connection.QueryAsync("SELECT META(i).id AS id, SEARCH_SCORE(i) AS score FROM items i WHERE SEARCH(i.t, @q)",
            new Dictionary<string, object?> { ["q"] = "blue" }, harness.Token);

        var expected = oracle.Evaluate("blue", "t");
        foreach (var row in rows)
        {
            expected.Remove(row[0].ShouldBeOfType<string>(), out double rank).ShouldBeTrue();
            ((double)row[1].ShouldBeOfType<decimal>()).ShouldBe(rank, DocumentSearchOracle.Tolerance);
        }
        expected.ShouldBeEmpty();
    }
}
