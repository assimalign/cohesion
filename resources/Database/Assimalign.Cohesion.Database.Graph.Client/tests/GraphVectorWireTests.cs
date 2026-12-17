using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

public sealed class GraphVectorWireTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Vector and array parameters return Float64 scores over both transports")]
    [InlineData(false)] [InlineData(true)]
    public async Task QueryAsync_Vector_ShouldReadParameterAndScore(bool tcp)
    {
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:N {v:vector([1,0])})-[:R {v:vector([1,0])}]->(:N)", cancellationToken: harness.Token);
        foreach (var item in new[] { ("(x:N)", "(x)"), ("()-[x:R]-()", "()-[x]->()") })
        {
            await connection.ExecuteAsync($"CREATE VECTOR INDEX ix FOR {item.Item1} ON x.v OPTIONS {{dimension:2}}", cancellationToken: harness.Token);
            foreach (var query in new object[] { DatabaseVector.Create([0, 1]), new float[] { 0, 1 } })
            {
                var rows = await connection.QueryAsync(
                    $"MATCH {item.Item2} SEARCH x IN (VECTOR INDEX ix FOR $q LIMIT 1) SCORE AS s RETURN x.v,s",
                    new Dictionary<string, object?> { ["q"] = query }, harness.Token);
                var hit = rows.ShouldHaveSingleItem();
                hit[0].ShouldBe(DatabaseVector.Create([1, 0]));
                hit[1].ShouldBeOfType<double>().ShouldBe(0.5d);
            }
            await connection.ExecuteAsync("DROP INDEX ix", cancellationToken: harness.Token);
        }
    }
}
