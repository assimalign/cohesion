using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

public sealed class GraphFullTextWireTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Ranked full-text queries return Float64 over both transports")]
    [InlineData(false)] [InlineData(true)]
    public async Task QueryAsync_FullText_ShouldReadParameterAndScore(bool tcp)
    {
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:N {p:'auto'})-[:R {p:'auto'}]->(:N)", cancellationToken: harness.Token);
        foreach (var item in new[] { ("(x:N)", "(x)"), ("()-[x:R]-()", "()-[x]->()") })
        {
            await connection.ExecuteAsync($"CREATE FULLTEXT INDEX ix FOR {item.Item1} ON EACH [x.p]", cancellationToken: harness.Token);
            var rows = await connection.QueryAsync($"MATCH {item.Item2} SEARCH x IN (FULLTEXT INDEX ix FOR $q) SCORE AS s RETURN x.p,s",
                new Dictionary<string, object?> { ["q"] = "AUT*" }, harness.Token);
            var hit = rows.ShouldHaveSingleItem();
            hit[0].ShouldBe("auto");
            hit[1].ShouldBeOfType<double>().ShouldBeGreaterThan(0d);
            await connection.ExecuteAsync("DROP INDEX ix", cancellationToken: harness.Token);
        }
    }
}
