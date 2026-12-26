using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphVectorBudgetTests
{
    private readonly ITestOutputHelper _output;

    public GraphVectorBudgetTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Graph] - Counted work stops at the same first refused unit as single charges")]
    public void Consume_CountedWork_ShouldMatchSingleCharges()
    {
        var observations = new List<int>();
        var counted = new GraphPlanExecutor.ExpansionBudget(20_000) { OnConsume = observations.Add };
        var single = new GraphPlanExecutor.ExpansionBudget(20_000);

        counted.Consume(0);
        counted.Consume(20_000);
        for (int i = 0; i < 20_000; i++) { single.Consume(); }
        counted.Consumed.ShouldBe(single.Consumed);
        var expected = Should.Throw<GraphPlanningException>(() => single.Consume());
        var failure = Should.Throw<GraphPlanningException>(() => counted.Consume(2_000));

        observations.ShouldBe(new[] { 20_000, 20_001 });
        counted.Consumed.ShouldBe(single.Consumed);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05004");
        failure.Message.ShouldBe(expected.Message);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Default work grant refuses the first oversized vector workload")]
    [InlineData(0, 500)] [InlineData(1, 250)] [InlineData(2, 490)]
    public async Task Execute_DefaultWork_ShouldRejectFirstExcess(int operation, int refusal)
    {
        await using var engine = GraphDatabaseEngine.Create("limits", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        const string ddl = "CREATE VECTOR INDEX ix FOR (n:N) ON n.v OPTIONS {dimension:2000}";
        const string search = "MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR $v LIMIT 501) SCORE AS s RETURN n.k,s";
        var parameters = new Dictionary<string, object?>
        {
            ["v"] = Types.DatabaseVector.Create(Enumerable.Repeat(1f, 2000).ToArray()),
            ["next"] = Types.DatabaseVector.Create(Enumerable.Repeat(-1f, 2000).ToArray()),
            ["keys"] = Enumerable.Range(1, refusal - 1).ToArray(),
        };
        await session.ExecuteAsync("FOR k IN $keys INSERT (:N {k:k,v:$v})", parameters);
        if (operation != 0) { await session.ExecuteAsync(ddl); }
        await Execute();
        if (operation == 0) { await session.ExecuteAsync("DROP INDEX ix"); }
        await session.ExecuteAsync($"INSERT (:N {{k:{refusal},v:$v}})", parameters);
        var failure = await Should.ThrowAsync<DatabaseException>(Execute);
        failure.Diagnostics.ShouldContain(item => item.Code == "CG05004", failure.Message);
        if (operation == 0) { (await GraphStatements.RowsAsync(session, "SHOW INDEXES")).ShouldBeEmpty(); }
        else
        {
            var rows = await RowsAsync(session, search.Replace("501", "10"), parameters);
            rows.Count.ShouldBe(10);
            rows.ShouldAllBe(row => (double)row[1]! == 1d);
        }

        async Task Execute()
        {
            if (operation == 0) { await session.ExecuteAsync(ddl); }
            else if (operation == 1)
            {
                await session.ExecuteAsync("BEGIN");
                try { await session.ExecuteAsync("MATCH (n:N) SET n.v=$next", parameters); }
                finally { await session.ExecuteAsync("ROLLBACK"); }
            }
            else { (await RowsAsync(session, search, parameters)).Count.ShouldBe(refusal - 1); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Vector work and memory grants refuse adjacent sizes atomically")]
    [InlineData(0, 34, 1_590_566)]
    [InlineData(1, 56, 1_594_392)]
    [InlineData(2, 20_008, 2_099_784)]
    public async Task Execute_VectorGrant_ShouldRefuseFirstExcess(int operation, long expectedWork, long expectedBytes)
    {
        await using var engine = GraphDatabaseEngine.Create("grants", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        const string ddl = "CREATE VECTOR INDEX ix FOR (n:N) ON n.v OPTIONS {dimension:2}";
        const string search = "MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1,0] LIMIT 8) SCORE AS s RETURN n.k,s";
        const string update = "MATCH (n:N) SET n.v=vector([0,1])";
        var statement = operation switch { 0 => ddl, 1 => update, _ => search };
        await session.ExecuteAsync("FOR k IN [1,2,3,4,5,6,7,8] INSERT (:N {k:k,v:vector([1,0])})");
        if (operation != 0) { await session.ExecuteAsync(ddl); }

        await Execute(new());
        var metrics = session.LastStatementMetrics!;
        long work = metrics.Consumed;
        long bytes = metrics.Memory.PeakRetainedBytes;
        _output.WriteLine($"operation={operation} work={work} bytes={bytes}");
        work.ShouldBe(expectedWork);
        bytes.ShouldBe(expectedBytes);
        await Reset();
        await Execute(new() { WorkUnits = work, MemoryBytes = bytes });
        await Reset();
        foreach (bool workBound in new[] { true, false })
        {
            var limits = workBound ? new GraphQueryLimits { WorkUnits = work - 1 } : new GraphQueryLimits { MemoryBytes = bytes - 1 };
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await Execute(limits));
            failure.Diagnostics.ShouldContain(item => item.Code == (workBound ? "CG05004" : "CG05020"), failure.Message);
            session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
            if (operation == 0) { (await GraphStatements.RowsAsync(session, "SHOW INDEXES")).ShouldBeEmpty(); }
            else
            {
                if (operation == 1) { await session.ExecuteAsync("ROLLBACK"); }
                var rows = await RowsAsync(session, search);
                rows.Count.ShouldBe(8);
                rows.ShouldAllBe(row => (double)row[1]! == 1d);
            }
        }

        async Task Execute(GraphQueryLimits limits)
        {
            if (operation == 1) { await session.ExecuteAsync("BEGIN"); }
            var request = GraphQueryRequest.FromGql(statement, null, limits);
            if (await session.ExecuteAsync(request, CancellationToken.None) is DatabaseResultSet result)
            {
                await using (result)
                {
                    int count = 0;
                    await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { count++; }
                    count.ShouldBe(8);
                }
            }
        }

        async Task Reset()
        {
            if (operation == 0) { await session.ExecuteAsync("DROP INDEX ix"); }
            if (operation == 1) { await session.ExecuteAsync("ROLLBACK"); }
        }
    }
}
