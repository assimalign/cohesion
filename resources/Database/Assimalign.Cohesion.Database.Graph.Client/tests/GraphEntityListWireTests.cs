using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

public sealed class GraphEntityListWireTests
{
    private const string chain = "MATCH (a:N {k:1})-[rs:T]->{1,3}(b) ";

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Entity lists: Should receive the values of the in-process result")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_EntityListsAndMaps_ShouldEqualInProcessAsync(bool tcp)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var local = await harness.Database.CreateSessionAsync(harness.Token);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await SeedAsync(connection, harness);
        string[] queries =
        [
            // Group variables
            chain + "RETURN rs ORDER BY size(rs)",
            chain + "RETURN rs, b.k, rs[0].w, size(rs) ORDER BY b.k",
            "MATCH (a:N {k:1})-[rs:T]->{0,2}(b) RETURN rs ORDER BY b.k",
            "MATCH (a:N {k:4})-[rs:T]->{0,1}(b) RETURN rs",
            chain + "RETURN rs[1..], [r IN rs | endNode(r)] ORDER BY b.k",
            // Aggregates
            "MATCH (n:N) RETURN collect(n)",
            "MATCH (n:N) RETURN n.k % 2 AS parity, collect(n) ORDER BY parity",
            "MATCH ()-[r:T]->() RETURN collect(r), collect(DISTINCT r)",
            "MATCH (n:Missing) RETURN collect(n)",
            "OPTIONAL MATCH (n:Missing) RETURN collect(n), [n], {n:n}",
            "MATCH p=(:N {k:1})-[:T]->{1,3}() RETURN collect(p)",
            chain + "RETURN collect(rs)",
            // Lists and maps with entities
            "MATCH (a:N {k:1})-[r:T]->(b) RETURN [a,b], [r], [], [NULL,a], {a:a,r:r,list:[a,{b:b}],none:NULL,k:a.k}",
            "MATCH (a:N {k:1})-[r:T]->(b) RETURN [a,1,'x',r,[b]], [[[[a]]]]",
            "MATCH (n:N) RETURN n.k, [n] AS self ORDER BY n.k DESC SKIP 1 LIMIT 2",
            "MATCH p=(a:N {k:1})-[:T]->{2}(b) RETURN nodes(p), relationships(p), [p], {p:p}, [n IN nodes(p) WHERE n.k>1 | n]",
            "MATCH (a:N {k:1}) RETURN [(a)-[r:T]->(b) | {r:r,b:b}], [p=(a)-[:T]->() | p]",
            "RETURN [(:Missing)-[r:T]->(b) | b]",
            "MATCH (a:N) WITH collect(a) AS xs RETURN xs, xs[0..2], reduce(s=[],x IN xs | [s,x])",
            // A column with an entity in one row and a list in another
            "MATCH (n:N) RETURN CASE WHEN n.k=1 THEN n ELSE [n] END AS x ORDER BY n.k",
            "MATCH p=(a:N {k:1})-[r:T]->(b) RETURN [a,[a]][0], {r:r,rs:[r]}.r, [p,[p]][0]",
            // A long list that every row carries
            "MATCH (a:N), (b:N), (c:N) WITH collect(a) AS xs MATCH (m:N) RETURN m.k, xs, [xs, m] ORDER BY m.k",
            // Stages and set operators
            "MATCH (a:N) RETURN DISTINCT [labels(a)[0]] AS x, [a] AS xs ORDER BY xs[0].k",
            "MATCH (a:N {k:1}) RETURN [a] AS x UNION ALL MATCH (a:N {k:2}) RETURN [a] AS x UNION ALL RETURN [] AS x",
            "RETURN NULL AS x UNION ALL MATCH (a:N {k:1}) RETURN [a] AS x",
            "MATCH (a:N {k:1}) CALL (a) { MATCH (a)-[r]->(b) RETURN collect(b) AS next } RETURN next",
            // A property of every storable type, on both entities
            "MATCH (a:Typed)-[r:TYPED]->(b) RETURN [a,r,b], collect(r)",
        ];

        foreach (string query in queries)
        {
            // Act
            var expected = await GraphValueText.ExecuteAsync(local, query, null, harness.Token);
            var received = await connection.QueryAsync(query, cancellationToken: harness.Token);

            // Assert
            expected.ShouldNotBeEmpty(query);
            received.Select(row => string.Join(" | ", row.ToArray().Select(GraphValueText.Describe))).ShouldBe(expected, query);
        }
        var typed = (await connection.QueryAsync("MATCH (a:Typed)-[r:TYPED]->() RETURN [a,r]", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0].ShouldBeOfType<object?[]>();
        var parameters = Typed();
        foreach (var properties in new[] { typed[0].ShouldBeOfType<GraphNode>().Properties, typed[1].ShouldBeOfType<GraphRelationship>().Properties })
        {
            properties.Count.ShouldBe(parameters.Count);
            foreach (var (name, value) in parameters) { properties[name].ShouldBe(value); properties[name]?.GetType().ShouldBe(value?.GetType()); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Entity lists: Should return what the statement wrote until it is rolled back")]
    public async Task QueryAsync_EntityListsAfterWrites_ShouldReturnWrittenStateAsync()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);

        // Act
        var inserted = (await connection.QueryAsync("INSERT (a:X {k:1})-[r:T {w:2}]->(b:Y) RETURN [a,b], {r:r}", cancellationToken: harness.Token)).ShouldHaveSingleItem();
        await connection.QueryAsync("START TRANSACTION", cancellationToken: harness.Token);
        var changed = (await connection.QueryAsync("MATCH (a:X) SET a.k=5, a:Z RETURN collect(a)", cancellationToken: harness.Token)).ShouldHaveSingleItem();
        await connection.QueryAsync("ROLLBACK", cancellationToken: harness.Token);
        var after = (await connection.QueryAsync("MATCH (a:X) RETURN [a]", cancellationToken: harness.Token)).ShouldHaveSingleItem();

        // Assert
        var nodes = inserted[0].ShouldBeOfType<object?[]>().Cast<GraphNode>().ToArray();
        var edge = inserted[1].ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>()!["r"].ShouldBeOfType<GraphRelationship>();
        (edge.From, edge.To, edge.Type).ShouldBe((nodes[0].Id, nodes[1].Id, "T"));
        nodes[1].Properties.ShouldBeEmpty();
        var updated = changed[0].ShouldBeOfType<object?[]>().ShouldHaveSingleItem().ShouldBeOfType<GraphNode>();
        updated.Id.ShouldBe(nodes[0].Id);
        updated.Labels.ShouldBe(["X", "Z"], ignoreOrder: true);
        updated.Properties["k"].ShouldBe(5L);
        var restored = after[0].ShouldBeOfType<object?[]>().ShouldHaveSingleItem().ShouldBeOfType<GraphNode>();
        restored.Labels.ShouldBe(["X"]);
        restored.Properties["k"].ShouldBe(1L);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Entity lists: Should refuse a row above the size bound before output and before writes apply")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_EntityRowAboveSizeBound_ShouldRefuseAsync(bool tcp)
    {
        // Arrange: 8,000 characters in the node and 2,150 references to it pass 16 MiB, 2,050 do not.
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var local = await harness.Database.CreateSessionAsync(harness.Token);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:Large {text:$text})", new Dictionary<string, object?> { ["text"] = new string('a', 8_000) }, harness.Token);
        Dictionary<string, object?> Times(int count) => new() { ["xs"] = Enumerable.Range(0, count).ToArray() };
        const string query = "MATCH (n:Large) RETURN [x IN $xs | n] AS nodes";
        const string union = query + " UNION ALL RETURN [] AS nodes";

        // Act
        var accepted = await connection.QueryAsync(query, Times(2_050), harness.Token);
        var error = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(query, Times(2_150), harness.Token));
        var unionError = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(union, Times(2_150), harness.Token));
        var write = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(
            "MATCH (n:Large) INSERT (:Unwritten) RETURN [x IN $xs | n]", Times(2_150), harness.Token));
        var embedded = await GraphValueText.ExecuteAsync(local, query, Times(2_150), harness.Token);
        var embeddedUnion = await GraphValueText.ExecuteAsync(local, union, Times(2_150), harness.Token);

        // Assert
        accepted.ShouldHaveSingleItem()[0].ShouldBeOfType<object?[]>().Length.ShouldBe(2_050);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02013");
        unionError.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02013");
        write.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02013");
        embedded.ShouldHaveSingleItem().Length.ShouldBeGreaterThan(2_150 * 8_000, "A result in process shares its nodes, so it has no bound on their content.");
        embeddedUnion.ShouldBe([embedded[0], "[]"]);
        (await connection.QueryAsync("MATCH (n:Unwritten) RETURN count(n)", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0].ShouldBe(0L);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Entity lists: Should refuse a received entity as a parameter")]
    public async Task QueryAsync_EntityParameter_ShouldRefuseBeforeSendingAsync()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        object? list = (await connection.QueryAsync("INSERT (a:X) RETURN [a]", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0];

        // Act / Assert
        await Should.ThrowAsync<DatabaseTypeException>(async () => await connection.QueryAsync("RETURN $xs", new Dictionary<string, object?> { ["xs"] = list }, harness.Token));
        (await connection.QueryAsync("RETURN 7", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0].ShouldBe(7L);
    }

    private static async Task SeedAsync(GraphConnection connection, GraphClientTestHarness harness)
    {
        await connection.ExecuteAsync(
            "INSERT (:N:First {k:1,name:'é'})-[:T {w:1}]->(:N {k:2})-[:T {w:2,since:'x'}]->(:N {k:3})-[:T]->(:N {k:4})", cancellationToken: harness.Token);
        var parameters = Typed();
        string map = "{" + string.Join(',', parameters.Keys.Select(name => name + ":$" + name)) + "}";
        await connection.ExecuteAsync("INSERT (:Typed " + map + ")-[:TYPED " + map + "]->()", parameters, harness.Token);
    }

    private static Dictionary<string, object?> Typed() => new()
    {
        ["yes"] = true, ["tiny"] = (sbyte)-1, ["octet"] = (byte)200, ["small"] = (short)-2, ["ushort"] = (ushort)60_000,
        ["int"] = 3, ["uint"] = 4_000_000_000U, ["long"] = 4L, ["ulong"] = ulong.MaxValue, ["single"] = 0.1f, ["dbl"] = 0.1d,
        ["amount"] = 1.20m, ["text"] = "é\0", ["vec"] = DatabaseVector.Create([1.5f, -2f]), ["place"] = GraphPoint.Create(4979, 1, 2, 3),
    };
}
