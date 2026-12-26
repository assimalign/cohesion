using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GqlUnselectedMatchAllocationTests
{
    private readonly ITestOutputHelper _output;

    public GqlUnselectedMatchAllocationTests(ITestOutputHelper output) { _output = output; }

#if !DEBUG
    [Theory(DisplayName = "Cohesion Test [Graph] - Unselected MATCH retains base execution allocation budgets (#1734)")]
    // Review measurements at e0e776aac: 9,160 / 28,696 / 204,546 bytes per match.
    // The smaller fixture below has a ceiling of its own, 128 bytes above what it measures.
    [InlineData("MATCH (a:Start) RETURN a.k", 9160L, 5808L + 128)]
    [InlineData("MATCH (a:Start)->(b) RETURN a.k", 28696L, 22184L + 128)]
    [InlineData("MATCH (a:Start) ((x)->(y)){0,3} (b) RETURN a.k", 204546L, 107328L + 128)]
    public async Task MatchAsync_UnselectedPaths_ShouldKeepBaseAllocationBudgetAsync(string source, long baseline, long fixtureCeiling)
    {
        // Arrange: keep parsing, planning, snapshot acquisition and warmup outside measurement.
        await using var engine = GraphDatabaseEngine.Create("allocation", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT (a:Start {k:0})-[:T]->(b {k:1})-[:T]->(c {k:2}), " +
            "(a)-[:T]->(c), (c)-[:T]->(a), (c)-[:T]->(c), (:Other)", cancellationToken: CancellationToken.None);
        long bytes = await database.RunAsync(session, operation =>
        {
            var plan = new GraphPlanner(database, operation.Context.Snapshot).Plan(
                GraphQueryRequest.FromGql(source).Statement.GqlExpression).MatchClauses[0].Paths[0];
            void Match()
            {
                var output = new List<Dictionary<string, object?>>();
                var pending = GraphPlanExecutor.MatchAsync(database, operation, plan, new(StringComparer.Ordinal), output,
                    new GraphPlanExecutor.ExpansionBudget(), null, CancellationToken.None);
                pending.IsCompletedSuccessfully.ShouldBeTrue(); // The measured in-memory loop cannot change threads.
                pending.GetAwaiter().GetResult();
                GC.KeepAlive(output);
            }
            for (int i = 0; i < 100; i++) { Match(); }
            // Act: minimum of five warmed rounds, 100 complete matches per round.
            long minimum = long.MaxValue;
            for (int round = 0; round < 5; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++) { Match(); }
                minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            return ValueTask.FromResult(minimum / 100);
        }, CancellationToken.None);
        // Assert
        _output.WriteLine($"{source}: {bytes} bytes/match; review ceiling={baseline}; fixture ceiling={fixtureCeiling}");
        bytes.ShouldBeLessThanOrEqualTo(baseline);
        bytes.ShouldBeLessThanOrEqualTo(fixtureCeiling);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - MATCH: what one more node of a label costs")]
    // A node holds a text of 100 characters. The matches of a scan share all other state but their bindings.
    [InlineData("MATCH (a:Big) RETURN a.k", 1282L + 32)]
    [InlineData("MATCH (a:Big)-[:T]->(b) RETURN a.k", 10465L + 128)]
    public async Task MatchAsync_OneMoreNode_ShouldAllocateNoMoreThanItsValuesNeedAsync(string source, long ceiling)
    {
        // Arrange
        long few = await MeasureAsync(source, 100);
        long many = await MeasureAsync(source, 1100);

        // Act
        long bytes = (many - few) / 1000;

        // Assert
        _output.WriteLine($"{source}: {bytes} bytes/node");
        bytes.ShouldBeLessThanOrEqualTo(ceiling);
    }

    private static async Task<long> MeasureAsync(string source, int nodes)
    {
        await using var engine = GraphDatabaseEngine.Create("allocation", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("UNWIND $rows AS x INSERT (:Big {k: x, text: $text})-[:T]->(:Other {k: x})", new Dictionary<string, object?>
        {
            ["rows"] = Enumerable.Range(0, nodes).Select(value => (object?)(long)value).ToArray(), ["text"] = new string('a', 100),
        }, CancellationToken.None);
        return await database.RunAsync(session, operation =>
        {
            var plan = new GraphPlanner(database, operation.Context.Snapshot).Plan(
                GraphQueryRequest.FromGql(source).Statement.GqlExpression).MatchClauses[0].Paths[0];
            long minimum = long.MaxValue;
            for (int round = 0; round < 10; round++)
            {
                var output = new List<Dictionary<string, object?>>(nodes);
                long before = GC.GetAllocatedBytesForCurrentThread();
                var pending = GraphPlanExecutor.MatchAsync(database, operation, plan, new(StringComparer.Ordinal), output,
                    new GraphPlanExecutor.ExpansionBudget(), null, CancellationToken.None);
                pending.IsCompletedSuccessfully.ShouldBeTrue();
                pending.GetAwaiter().GetResult();
                minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
                output.Count.ShouldBe(nodes);
            }
            return ValueTask.FromResult(minimum);
        }, CancellationToken.None);
    }
#endif
}
