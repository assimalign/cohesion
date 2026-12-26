#if !DEBUG
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphStatementCacheAllocationTests
{
    private readonly ITestOutputHelper _output;

    public GraphStatementCacheAllocationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Statement cache: Should halve what parsing and planning a point statement allocate (#1538)")]
    [InlineData("MATCH (p:Person {id: $id}) RETURN p")]
    [InlineData("MATCH (p:Person) WHERE p.id = $id RETURN p.name AS name, p.age AS age")]
    [InlineData("MATCH (p:Person {id: $id})-[k:KNOWS]->(q:Person) RETURN q.name AS name, k.since AS since")]
    [InlineData("MATCH (p:Person {id: $id}) WHERE EXISTS { MATCH (p)-[:KNOWS]->(q) } RETURN p.name AS name")]
    [InlineData("MATCH (p:Person {id: $id}) SET p.name = $name")]
    [InlineData("INSERT (:Person {id: $id, name: $name})")]
    public async Task ReadStatement_RepeatedPointStatement_ShouldAllocateLessThanHalfAsync(string query)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("statements", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX by_id FOR (p:Person) ON (p.id)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("FOR i IN [1, 2, 3, 4, 5, 6, 7, 8, 9] INSERT (:Person {id: i, name: 'x', age: i})-[:KNOWS {since: i}]->(:Person {id: i + 10})",
            cancellationToken: CancellationToken.None);
        var parameters = new Dictionary<string, object?> { ["id"] = 7L, ["name"] = "y" };

        // Act
        var (first, repeated) = await database.RunAsync(session, operation =>
        {
            GraphPlan Plan(GraphStatement? shared) => new GraphPlanner(database, operation.Context.Snapshot).Plan(
                (shared?.Syntax ?? GraphQueryRequest.FromGql(engine.ParserOptions, query, parameters).Statement).GqlExpression, parameters, shared: shared);
            long alone = Measure(() => Plan(null));
            return ValueTask.FromResult((alone, Measure(() => Plan(database.ReadStatement(query)))));
        }, CancellationToken.None);

        // Assert
        _output.WriteLine($"{query}: {first:N0} bytes for a new text, {repeated:N0} for a repeated one");
        repeated.ShouldBeLessThan(first / 2);
    }

    private static long Measure(Func<object> run)
    {
        for (int i = 0; i < 100; i++) { GC.KeepAlive(run()); }
        long minimum = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) { GC.KeepAlive(run()); }
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return minimum / 100;
    }
}
#endif
