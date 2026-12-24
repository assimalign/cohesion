using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphExplainTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - EXPLAIN: anchor and every expansion follow the chosen graph plan")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_Match_ShouldDescribeAnchorAndExpansionsAsync(bool index)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("graph-explain", new());
        var database = await engine.CreateDatabaseAsync("explain", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT (a:Person {name:'Ada'})-[:KNOWS]->(b:Person {name:'Bob'})-[:KNOWS]->(c:Person {name:'Cy'})", cancellationToken: CancellationToken.None);
        if (index) { await GraphStatements.RunAsync(session, "CREATE INDEX by_name FOR (n:Person) ON (n.name)", CancellationToken.None); }

        // Act
        var rows = await RowsAsync(session, "EXPLAIN MATCH (a:Person {name:'Ada'})-[:KNOWS]->(b)-[:KNOWS]->(c) RETURN a");
        // Assert
        rows.Count(row => Equals(row[2], "Expand")).ShouldBe(index ? 2 : 1);
        var anchor = rows[2];
        anchor[2].ShouldBe(index ? "IndexSeek" : "RelationshipTypeScan");
        anchor[3].ShouldBe(index ? "Person" : "KNOWS");
        anchor[4].ShouldBe(index ? "by_name" : null);
        if (index) { anchor[5].ShouldBe("node=0; property=name; value='Ada'"); }
        rows[3][1].ShouldBe(2);
        if (index) { rows[4][1].ShouldBe(3); }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - EXPLAIN: writes change neither nodes nor relationships after commit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_ExplainedMutations_ShouldLeaveGraphUnchangedAsync(bool explicitTransaction)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("graph-explain-writes", new());
        var database = await engine.CreateDatabaseAsync("writes", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT (a:Person {name:'Ada'})-[:KNOWS]->(b:Person {name:'Bob'})", cancellationToken: CancellationToken.None);
        var beforeNodes = await RowsAsync(session, "MATCH (n) RETURN n.name");
        var beforeEdges = await RowsAsync(session, "MATCH (a)-[r]->(b) RETURN a.name, b.name");
        var transaction = explicitTransaction ? await session.BeginTransactionAsync(CancellationToken.None) : null;
        // Act
        foreach (string source in new[] { "INSERT (:Person {name:'Cy'})", "INSERT (:Person {name:'Dee'})-[:KNOWS]->(:Person {name:'Eve'})",
            "MATCH (a:Person) DELETE a", "MATCH (a:Person) DETACH DELETE a" })
        {
            var description = await RowsAsync(session, "EXPLAIN " + source);
            description.ShouldNotBeEmpty();
        }
        if (transaction is not null) { await transaction.CommitAsync(CancellationToken.None); await transaction.DisposeAsync(); }
        // Assert
        (await RowsAsync(session, "MATCH (n) RETURN n.name")).Select(row => row[0]).ShouldBe(beforeNodes.Select(row => row[0]), ignoreOrder: true);
        (await RowsAsync(session, "MATCH (a)-[r]->(b) RETURN a.name, b.name")).Select(row => string.Join(",", row))
            .ShouldBe(beforeEdges.Select(row => string.Join(",", row)), ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - EXPLAIN: every graph plan record has a closed description mapping")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test-only enumeration; shipped description dispatch is pattern matching.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Test-only uninitialized records exercise only type patterns.")]
    public void Describe_EveryGraphPlanRecord_ShouldHaveMapping()
    {
        // Arrange / Act
        var types = typeof(GraphPlan).Assembly.GetTypes().Where(type => type.Namespace == typeof(GraphPlan).Namespace &&
            !type.IsAbstract && type.Name.EndsWith("Plan", StringComparison.Ordinal)).ToArray();
        // Assert
        types.ShouldNotBeEmpty();
        foreach (var type in types) { GraphPlanner.DescribeOperator(RuntimeHelpers.GetUninitializedObject(type)).ShouldNotBeNullOrEmpty(type.Name); }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - EXPLAIN: multiple MATCH clauses describe ordered joins and optional null extension")]
    [InlineData("EXPLAIN MATCH (a) OPTIONAL MATCH (a)->(b) WHERE b.x = 1 MATCH (b) RETURN a", "Match,OptionalMatch,Match", "filter=True; matches_nothing=False; nulls=b")]
    [InlineData("EXPLAIN OPTIONAL MATCH (a) RETURN a", "OptionalMatch", "filter=False; matches_nothing=False; nulls=a")]
    public async Task Execute_MatchClauses_ShouldDescribeJoinBoundariesAsync(string source, string operators, string optionalDetail)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("optional-explain", new());
        var database = await engine.CreateDatabaseAsync("optional", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        // Act
        var rows = await RowsAsync(session, source);
        // Assert
        rows.Where(row => Equals(row[1], 0) && row[2] is "Match" or "OptionalMatch").Select(row => row[2])
            .ShouldBe(operators.Split(','));
        rows.Single(row => Equals(row[2], "OptionalMatch"))[5].ShouldBe(optionalDetail);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - EXPLAIN: sort and paging describe keys and validated counts")]
    public async Task Execute_OrderPaging_ShouldDescribeStageAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("sort-explain", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        // Act
        var rows = await RowsAsync(session, "EXPLAIN RETURN 1 AS value ORDER BY value DESC NULLS LAST OFFSET 2 LIMIT 3");
        // Assert
        rows.Single(row => Equals(row[2], "SortPage"))[5].ShouldBe("offset=2; limit=3");
        rows.Single(row => Equals(row[2], "SortKey"))[5].ShouldBe("expression=value; direction=Descending; nulls=Last");
    }

    private static async Task<List<object?[]>> RowsAsync(GraphDatabaseSession session, string source)
    {
        await using var result = (await session.ExecuteAsync(source, cancellationToken: CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        { rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
        return rows;
    }
}
