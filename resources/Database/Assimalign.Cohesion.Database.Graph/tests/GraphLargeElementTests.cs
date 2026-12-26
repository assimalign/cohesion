using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// Nodes and relationships past one storage record, through GQL.
/// </summary>
public sealed class GraphLargeElementTests
{
    private const int labelCount = 10_000;

    [Fact(DisplayName = "Cohesion Test [Graph] - Large elements: 10,000 labels and a 1 MB property work in GQL and survive a restart")]
    public async Task ExecuteAsync_ManyLabelsAndLargeProperty_ShouldBehaveLikeAnyNode()
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory("cohesion-graph-large-").FullName;
        string[] labels = [.. Enumerable.Range(0, labelCount).Select(i => $"L{i:D5}")];
        var parameters = new Dictionary<string, object?> { ["text"] = string.Concat(Enumerable.Range(0, 125_000).Select(i => $"{i:D7},")) };
        try
        {
            await using (var engine = GraphDatabaseEngine.Create("large", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("graph");
                await using var session = await database.CreateSessionAsync();
                await session.ExecuteAsync($"INSERT (:{string.Join("&", labels)} {{name: 'big', text: $text}}), (:L00000 {{name: 'small'}})", parameters);

                // Act: change one label, one small property, and roll back a change of the text.
                await session.ExecuteAsync("MATCH (n:L00001) SET n:Extra REMOVE n:L09999 SET n.count = 1");
                await session.ExecuteAsync("BEGIN");
                await session.ExecuteAsync("MATCH (n:L00001) SET n.text = 'gone' REMOVE n:L00002");
                await session.ExecuteAsync("ROLLBACK");
                await VerifyAsync(database, session);
            }

            // Assert
            await using (var engine = GraphDatabaseEngine.Create("large", new() { RootPath = root }))
            {
                var database = await engine.OpenDatabaseAsync("graph");
                await using var session = await database.CreateSessionAsync();
                await VerifyAsync(database, session);
                await session.ExecuteAsync("MATCH (n:L00001) DELETE n");
                database.Coordinator.RunVersionPurgePass(default);
                database.DataStorage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();
                (await GraphStatements.RowsAsync(session, "MATCH (n) RETURN n.name")).ShouldHaveSingleItem()[0].ShouldBe("small");
            }
        }
        finally { Directory.Delete(root, recursive: true); }

        async Task VerifyAsync(GraphDatabase database, GraphDatabaseSession session)
        {
            (await GraphStatements.RowsAsync(session, "SHOW LABELS")).Count.ShouldBe(labelCount + 1);
            foreach (string label in new[] { "L00001", "L05000", "L09998", "Extra", "L00001&L05000&Extra" })
            {
                (await GraphStatements.RowsAsync(session, $"MATCH (n:{label}) RETURN n.name, n.count")).ShouldHaveSingleItem().ShouldBe(["big", 1L]);
            }
            (await GraphStatements.RowsAsync(session, "MATCH (n:L09999) RETURN n.name")).ShouldBeEmpty();
            (await GraphStatements.RowsAsync(session, "MATCH (n:L00000) RETURN n.name ORDER BY n.name")).Select(row => row[0]).ShouldBe(["big", "small"]);
            (await GraphTextIndexTests.RowsAsync(session, "MATCH (n {text: $pattern}) RETURN n.text", parameters["text"])).ShouldHaveSingleItem()[0].ShouldBe(parameters["text"]);
            var context = await database.Coordinator.BeginAsync(Transactions.IsolationLevel.Snapshot);
            try
            {
                database.Store.GetNodes("L00001", context.Snapshot).ShouldHaveSingleItem().Labels
                    .ShouldBe(labels.Where(label => label != "L09999").Append("Extra").Order(StringComparer.Ordinal));
            }
            finally { await database.Coordinator.RollbackAsync(context); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Large elements: a graph type checks every label and property of a large node")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_GraphType_ShouldCheckLargeNodes(bool closed)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("large", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        string[] labels = [.. Enumerable.Range(0, 300).Select(i => $"Implied{i:D3}")];
        string all = string.Join("&", closed ? labels : labels.Concat(Enumerable.Range(0, labelCount).Select(i => $"L{i:D5}")));
        await GraphStatements.RunAsync(session, $"ALTER CURRENT GRAPH TYPE SET {{(:Doc => :{string.Join("&", labels)} {{text :: STRING NOT NULL, n :: INTEGER}})}}{(closed ? " CLOSED" : "")}");
        var parameters = new Dictionary<string, object?> { ["text"] = new string('t', 100_000) };

        // Act
        await session.ExecuteAsync($"INSERT (:Doc&{all} {{text: $text, n: 1}})", parameters);
        await session.ExecuteAsync("MATCH (d:Doc) SET d.n = 2");
        foreach (string refused in new[]
        {
            "MATCH (d:Doc) SET d.n = 'text'",
            "MATCH (d:Doc) REMOVE d.text",
            "MATCH (d:Doc) REMOVE d:Implied200",
            closed ? "MATCH (d:Doc) SET d:Other" : "MATCH (d:Doc) SET d.text = 1",
        })
        {
            await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(refused), refused);
        }
        if (!closed) { await session.ExecuteAsync("MATCH (d:Doc) SET d:Other REMOVE d:L00500"); }

        // Assert
        (await GraphStatements.RowsAsync(session, "MATCH (d:Doc&Implied200) RETURN d.n, d.text")).ShouldHaveSingleItem().ShouldBe([2L, parameters["text"]]);
        database.DataStorage.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBeGreaterThan(closed ? 12 : 40);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Large elements: indexes, search, merge, projection and paths read large values and relationships")]
    public async Task ExecuteAsync_LargeValues_ShouldServeEveryReader()
    {
        // Arrange: indexes exist before the first two documents and are built over them again.
        await using var engine = GraphDatabaseEngine.Create("large", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        string filler = string.Concat(Enumerable.Repeat("lorem ipsum dolor sit amet ", 2000));
        foreach (string kind in new[] { "Early", "Late" })
        {
            if (kind == "Early") { await CreateIndexesAsync(kind); }
            for (int i = 0; i < 3; i++)
            {
                await session.ExecuteAsync($"INSERT (:{kind} {{k: $k, code: $code, text: $text, v: vector([1, $k]), at: point({{x: $k, y: 0}})}})-[:{kind}LINK {{k: $k, note: $text}}]->(:Sink)",
                    new Dictionary<string, object?> { ["k"] = (long)i, ["code"] = filler + i, ["text"] = $"{filler} needle{i}" });
            }
            if (kind == "Late") { await CreateIndexesAsync(kind); }
        }

        // Act and assert
        foreach (string kind in new[] { "Early", "Late" })
        {
            await CheckAsync($"MATCH (n:{kind}) WHERE n.code = $value RETURN n.k", filler + 1, 1L);
            await CheckAsync($"MATCH (n:{kind}) WHERE n.text CONTAINS $value RETURN n.k", "needle2", 2L);
            await CheckAsync($"MATCH (n:{kind}) WHERE point.distance(n.at, point({{x: 2, y: 0}})) < 0.5 RETURN n.k", null, 2L);
            await CheckAsync($"MATCH (n) SEARCH n IN (VECTOR INDEX {kind}Vector FOR [1, 0] LIMIT 1) SCORE AS s RETURN n.k", null, 0L);
            await CheckAsync($"MATCH (n) SEARCH n IN (FULLTEXT INDEX {kind}Full FOR 'needle1 lorem') SCORE AS s RETURN n.k LIMIT 1", null, 1L);
            await CheckAsync($"MATCH ()-[r:{kind}LINK]->(:Sink) WHERE r.note ENDS WITH $value RETURN r.k", "needle1", 1L);
            await CheckAsync($"MATCH (n:{kind})-[r]->() WHERE n.text = r.note RETURN n.k ORDER BY n.k", null, 0L, 1L, 2L);
            await CheckAsync($"MATCH (n:{kind}) RETURN DISTINCT size(n.text)", null, (long)filler.Length + 8);
            await session.ExecuteAsync($"MATCH (n:{kind}) WHERE n.code = $code SET n.code = $code || 'x'", new Dictionary<string, object?> { ["code"] = filler + 1 });
            await CheckAsync($"MATCH (n:{kind}) WHERE n.code = $value RETURN n.k", filler + 1);
            await CheckAsync($"MATCH (n:{kind}) WHERE n.code = $value RETURN n.k", filler + "1x", 1L);
        }
        await session.ExecuteAsync("MATCH (n) DETACH DELETE n");
        database.Coordinator.RunVersionPurgePass(default);
        database.DataStorage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();

        async Task CreateIndexesAsync(string kind)
        {
            await GraphStatements.RunAsync(session, $"CREATE INDEX {kind}Code FOR (n:{kind}) ON (n.code)");
            await GraphStatements.RunAsync(session, $"CREATE TEXT INDEX {kind}Text FOR (n:{kind}) ON (n.text)");
            await GraphStatements.RunAsync(session, $"CREATE FULLTEXT INDEX {kind}Full FOR (n:{kind}) ON EACH [n.text]");
            await GraphStatements.RunAsync(session, $"CREATE POINT INDEX {kind}Point FOR (n:{kind}) ON (n.at)");
            await GraphStatements.RunAsync(session, $"CREATE VECTOR INDEX {kind}Vector FOR (n:{kind}) ON n.v OPTIONS {{dimension: 2}}");
        }

        async Task CheckAsync(string gql, string? value, params long[] expected)
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(gql, value is null ? null : new Dictionary<string, object?> { ["value"] = value });
            var rows = new List<object?>();
            await foreach (var row in result.GetRowsAsync()) { rows.Add(row.GetValue(0)); }
            rows.ShouldBe(expected.Cast<object?>(), gql);
        }
    }
}
