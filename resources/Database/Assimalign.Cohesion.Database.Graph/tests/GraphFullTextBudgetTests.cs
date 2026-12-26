using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphFullTextBudgetTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Relationship full-text budgets cover build, mutation, detach and ranked endpoints")]
    [InlineData(true)] [InlineData(false)]
    public async Task Execute_RelationshipLimits_ShouldRollbackEveryStage(bool work)
    {
        await using var engine = GraphDatabaseEngine.Create("budgets", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("FOR k IN [1,2,3,4] INSERT (:N)-[:R {k:k,p:$p}]->(:Sink)",
            new Dictionary<string, object?> { ["p"] = "red".PadRight(2000) });
        const string ddl = "CREATE FULLTEXT INDEX ix FOR ()-[r:R]-() ON EACH [r.p]";
        const string search = "MATCH ()-[r]->() SEARCH r IN (FULLTEXT INDEX ix FOR 'red') SCORE AS s RETURN r.k,s";
        await Fail(ddl, 80, 65536);
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES")).ShouldBeEmpty();
        await session.ExecuteAsync(ddl);
        await Fail("MATCH ()-[r:R]->() SET r.p='blue'", 2200, 32768);
        await Fail("MATCH (n:N) DETACH DELETE n", 2200, 32768);
        await Fail(search, 12, 16384);
        (await RowsAsync(session, search)).Select(row => row[0]).ShouldBe([1L, 2L, 3L, 4L]);

        async Task Fail(string source, long units, long bytes)
        {
            var limits = work ? new GraphQueryLimits { WorkUnits = units } : new GraphQueryLimits { MemoryBytes = bytes };
            var request = GraphQueryRequest.FromGql(source, null, limits);
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(request, CancellationToken.None));
            failure.Diagnostics.ShouldContain(item => item.Code == (work ? "CG05004" : "CG05020"), source);
            session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Default full-text work grant accepts the preceding size and refuses the next")]
    [InlineData(0, 250)]
    [InlineData(1, 126)]
    [InlineData(2, 126)]
    public async Task Execute_DefaultWork_ShouldRejectFirstExcess(int operation, int refusal)
    {
        await using var engine = GraphDatabaseEngine.Create("default", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        const string ddl = "CREATE FULLTEXT INDEX ix FOR (n:N) ON EACH [n.p]";
        const string query = "MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR $q) SCORE AS s RETURN n.k,s";
        var parameters = new Dictionary<string, object?>
        {
            ["p"] = "red".PadRight(3996),
            ["next"] = "blue".PadRight(3996),
            ["q"] = operation == 2 ? "red".PadRight(999750) : "red",
        };
        await session.ExecuteAsync("FOR k IN [" + string.Join(',', Enumerable.Range(1, refusal - 1)) +
            "] INSERT (:N {k:k,p:$p})", parameters);
        if (operation != 0) { await session.ExecuteAsync(ddl); }
        await Execute();
        if (operation == 0) { await session.ExecuteAsync("DROP INDEX ix"); }
        await session.ExecuteAsync($"INSERT (:N {{k:{refusal},p:$p}})", parameters);
        var error = await Should.ThrowAsync<DatabaseException>(Execute);
        error.Diagnostics.ShouldContain(item => item.Code == "CG05004", error.Message);
        if (operation == 0) { (await GraphStatements.RowsAsync(session, "SHOW INDEXES")).ShouldBeEmpty(); }
        else
        {
            parameters["q"] = "red";
            (await RowsAsync(session, query, parameters)).Count.ShouldBe(refusal);
        }

        async Task Execute()
        {
            if (operation == 0) { await session.ExecuteAsync(ddl); }
            else if (operation == 1)
            {
                await session.ExecuteAsync("BEGIN");
                try { await session.ExecuteAsync("MATCH (n:N) SET n.p=$next", parameters); }
                finally { await session.ExecuteAsync("ROLLBACK"); }
            }
            else { await RowsAsync(session, query, parameters); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Full-text build, replacement and ranked scan refuse the first over-budget size atomically")]
    [InlineData(0, true, 80, 12)]
    [InlineData(0, false, 217088, 39)]
    [InlineData(1, true, 120, 9)]
    [InlineData(1, false, 65536, 15)]
    [InlineData(2, true, 32, 15)]
    [InlineData(2, false, 17408, 2)]
    public async Task Execute_BudgetBoundary_ShouldRestoreElementsAndPostings(int operation, bool work, long ceiling, int firstRefused)
    {
        await using var engine = GraphDatabaseEngine.Create("limits", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        const string ddl = "CREATE FULLTEXT INDEX ix FOR (n:N) ON EACH [n.p]";
        const string search = "MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'red') SCORE AS s RETURN n.k,s";
        var limits = work ? new GraphQueryLimits { WorkUnits = ceiling } : new GraphQueryLimits { MemoryBytes = ceiling };
        string statement = operation switch { 0 => ddl, 1 => "MATCH (n:N) SET n.p='blue'", _ => search };
        if (operation != 0) { await session.ExecuteAsync(ddl); }
        for (int size = 1; size <= 64; size++)
        {
            await session.ExecuteAsync($"INSERT (:N {{k:{size},p:'red'}})");
            if (operation == 1) { await session.ExecuteAsync("BEGIN"); }
            DatabaseException? failure = null;
            try
            {
                var request = GraphQueryRequest.FromGql(statement, null, limits);
                if (await session.ExecuteAsync(request, CancellationToken.None) is DatabaseResultSet result)
                {
                    await using (result)
                    {
                        int count = 0;
                        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { count++; }
                        count.ShouldBe(size);
                    }
                }
            }
            catch (DatabaseException error) { failure = error; }
            session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
            if (failure is null)
            {
                if (operation == 0) { await session.ExecuteAsync("DROP INDEX ix"); }
                if (operation == 1) { await session.ExecuteAsync("ROLLBACK"); }
                continue;
            }
            if (operation == 1) { await session.ExecuteAsync("ROLLBACK"); }
            failure.Diagnostics.ShouldContain(item => item.Code == (work ? "CG05004" : "CG05020"), failure.Message);
            if (operation == 0)
            {
                (await GraphStatements.RowsAsync(session, "SHOW INDEXES")).ShouldBeEmpty();
                await session.ExecuteAsync(ddl);
            }
            (await RowsAsync(session, search)).Count.ShouldBe(size);
            (await RowsAsync(session, "MATCH (n:N) WHERE n.p='red' RETURN n.k")).Count.ShouldBe(size);
            size.ShouldBe(firstRefused);
            return;
        }
        Assert.Fail("No refusal through 64 elements");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Full-text build keeps the references in the memory that is left and completes without it too")]
    public async Task CreateIndex_LimitWithoutReferences_ShouldAnswerTheSameSearches()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("references", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("FOR k IN [" + string.Join(',', Enumerable.Range(1, 600)) +
            "] INSERT (:N {k:k,p:CASE WHEN k % 3 = 0 THEN 'red green' ELSE 'red blue' END})");
        const string ddl = "CREATE FULLTEXT INDEX ix FOR (n:N) ON EACH [n.p]";
        const string search = "MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'green') SCORE AS s RETURN n.k,s ORDER BY n.k";
        await session.ExecuteAsync(ddl);
        var roomy = session.LastStatementMetrics!.Memory;
        long peak = roomy.PeakRetainedBytes;
        var expected = await RowsAsync(session, search);
        await session.ExecuteAsync("DROP INDEX ix");

        // Act
        await session.ExecuteAsync(GraphQueryRequest.FromGql(ddl, null, new GraphQueryLimits { MemoryBytes = peak - 1 }), CancellationToken.None);

        // Assert: the nodes lie on fewer than 256 pages, so their references take one grant of 256 groups.
        session.LastStatementMetrics!.Memory.PeakRetainedBytes.ShouldBe(peak - 256 * 16 - 32);
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        roomy.RetainedBytes.ShouldBe(0);
        var actual = await RowsAsync(session, search);
        actual.Count.ShouldBe(200);
        actual.SelectMany(row => row).ShouldBe(expected.SelectMany(row => row));
    }
}
