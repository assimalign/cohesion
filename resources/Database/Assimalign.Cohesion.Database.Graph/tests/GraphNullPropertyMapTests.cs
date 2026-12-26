using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// Covers NULL in the property map of a MATCH pattern: it compares as <c>=</c> does.
/// </summary>
public sealed class GraphNullPropertyMapTests
{
    // Nodes and relationships 1 and 4 store an explicit NULL in n, 2 store a value and 3 have no n.
    private const string seed = """
        INSERT (a:N {id: 1, n: NULL}), (b:N {id: 2, n: 5}), (c:N {id: 3}), (d:N {id: 4, n: NULL}),
            (a)-[:R {id: 1, n: NULL}]->(b), (b)-[:R {id: 2, n: 5}]->(c), (c)-[:R {id: 3}]->(d), (d)-[:R {id: 4, n: NULL}]->(a)
        """;

    /// <summary>
    /// A NULL in a property map matches no element, wherever the value comes from and wherever the map stands.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Property map: Should match nothing for NULL")]
    [InlineData("MATCH (a:N {n: NULL}) RETURN a.id")]
    [InlineData("MATCH (a {n: NULL}) RETURN a.id")]
    [InlineData("MATCH (a:N {n: $none}) RETURN a.id")]
    [InlineData("UNWIND [NULL] AS x MATCH (a:N {n: x}) RETURN a.id")]
    [InlineData("UNWIND [[5, NULL]] AS x MATCH (a:N {n: x[1]}) RETURN a.id")]
    [InlineData("UNWIND [{p: NULL}] AS x MATCH (a:N {n: x.p}) RETURN a.id")]
    [InlineData("MATCH (b:N {id: 1}) MATCH (a:N {n: b.n}) RETURN a.id")]
    [InlineData("MATCH (b:N {id: 3}) MATCH (a:N {n: b.n}) RETURN a.id")]
    [InlineData("MATCH (b:N {id: 1}), (a:N {n: b.n}) RETURN a.id")]
    [InlineData("MATCH (a:N {n: b.n}), (b:N {id: 1}) RETURN a.id")]
    [InlineData("MATCH (a:N {n: b.n})-[:R]->(b:N) RETURN a.id")]
    [InlineData("MATCH (:N)-[r:R {n: NULL}]->(:N) RETURN r.id")]
    [InlineData("MATCH (:N)-[r:R {n: $none}]->(:N) RETURN r.id")]
    [InlineData("MATCH (:N {id: 4})-[r:R {n: a.n}]->(a:N) RETURN r.id")]
    [InlineData("MATCH (a:N)-[:R {n: NULL}]->{1,2}(:N) RETURN a.id")]
    [InlineData("MATCH ANY SHORTEST (a:N {n: NULL})-[:R]->+(:N {id: 2}) RETURN a.id")]
    [InlineData("MATCH ANY SHORTEST (a:N)-[:R {n: NULL}]->+(:N {id: 1}) RETURN a.id")]
    [InlineData("MATCH ANY SHORTEST (a:N {id: 2})-[:R]->+(b:N {n: NULL}) RETURN b.id")]
    [InlineData("MATCH (a:N) WHERE EXISTS { (a)-[:R]->(:N {n: NULL}) } RETURN a.id")]
    [InlineData("MATCH (a:N {id: 4}) UNWIND [(a)-[:R]->(b:N {n: NULL}) | b.id] AS x RETURN x")]
    public async Task Execute_NullInPropertyMap_ShouldMatchNothingAsync(string source)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("null-map", new());
        var database = await engine.CreateDatabaseAsync("null-map", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync(seed, cancellationToken: CancellationToken.None);

        // Act
        var scanned = await ColumnAsync(session, source);
        await session.ExecuteAsync("CREATE INDEX n FOR (a:N) ON (a.n)", cancellationToken: CancellationToken.None);
        var indexed = await ColumnAsync(session, source);

        // Assert
        scanned.ShouldBeEmpty();
        indexed.ShouldBeEmpty();
    }

    /// <summary>
    /// The property map agrees with the predicate it stands for, and a stored NULL is found with IS NULL.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Property map: Should agree with the predicate it stands for")]
    [InlineData("MATCH (b:N) MATCH (a:N {n: b.n}) RETURN a.id", "MATCH (b:N) MATCH (a:N) WHERE a.n = b.n RETURN a.id", new long[] { 2 })]
    [InlineData("UNWIND [5, NULL] AS x MATCH (a:N {n: x}) RETURN a.id", "UNWIND [5, NULL] AS x MATCH (a:N) WHERE a.n = x RETURN a.id", new long[] { 2 })]
    [InlineData("OPTIONAL MATCH (a:N {n: NULL}) RETURN a.id", "OPTIONAL MATCH (a:N) WHERE a.n = NULL RETURN a.id", null)]
    [InlineData("MATCH (a:N) WHERE a.n IS NULL RETURN a.id", "MATCH (a:N) WHERE NOT a.n IS NOT NULL RETURN a.id", new long[] { 1, 3, 4 })]
    public async Task Execute_PropertyMapAndPredicate_ShouldAgreeAsync(string source, string predicate, long[]? expected)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("null-map", new());
        var database = await engine.CreateDatabaseAsync("null-map", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync(seed, cancellationToken: CancellationToken.None);
        object?[] ids = expected is null ? [null] : expected.Cast<object?>().ToArray();

        // Act
        var map = await ColumnAsync(session, source);
        var filter = await ColumnAsync(session, predicate);

        // Assert
        map.ShouldBe(ids, ignoreOrder: true);
        filter.ShouldBe(ids, ignoreOrder: true);
    }

    private static async Task<List<object?>> ColumnAsync(GraphDatabaseSession session, string source)
    {
        var parameters = source.Contains("$none", StringComparison.Ordinal) ? new Dictionary<string, object?> { ["none"] = null } : null;
        await using var result = (await session.ExecuteAsync(source, parameters, CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>();
        var values = new List<object?>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { values.Add(row.GetValue(0)); }
        return values;
    }
}
