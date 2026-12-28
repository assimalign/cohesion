using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Internal;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests;

public sealed class GraphSchemaVersionTests
{
    private readonly ITestOutputHelper _output;

    public GraphSchemaVersionTests(ITestOutputHelper output) => _output = output;

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - BuildAsync: Should preserve local rules, indexes and data across seeded versions")]
    public async Task BuildAsync_RandomVersions_ShouldConvergeOrLeaveTheTypeAndIndexesAlone()
    {
        // Arrange
        using var files = new GraphFiles();
        var localRules = new List<string>();

        foreach (int seed in new[] { 2261, 39075 })
        {
            var random = new Random(seed);
            for (int version = 0; version < 5; version++)
            {
                int number = localRules.Count;
                localRules.Add("rule" + number);
                GraphSchemaState before;
                string[] data;
                await using (var engine = await files.StartAsync())
                {
                    await using var writer = await GraphFiles.SessionAsync(engine);
                    if (number == 0) { await writer.ExecuteAsync("INSERT (:Item)"); }
                    string label = "Local" + number;
                    await writer.ExecuteAsync($"ALTER CURRENT GRAPH TYPE ADD {{(:{label} =>), (:{label})-[:Link{number} =>]->(:{label})}}");
                    await writer.ExecuteAsync($"CREATE INDEX ix{number} FOR (n:{label}) ON (n.tag)");
                    await writer.ExecuteAsync($"CREATE CONSTRAINT rule{number} FOR (n:{label}) REQUIRE n.tag IS NOT NULL");
                    await writer.ExecuteAsync($"INSERT (:{label} {{tag:'left'}})-[:Link{number}]->(:{label} {{tag:'right'}})");
                    data = await IdentitiesAsync(writer);
                    before = await GraphFiles.ReadAsync(writer);
                }

                // Each seed includes a rule the original Item violates, followed by a repair of the declaration.
                bool invalid = version == 3;
                var desired = Declare(random, invalid);

                // Act
                if (invalid)
                {
                    var error = await Should.ThrowAsync<DatabaseException>(async () =>
                        await files.Builder().AddDatabase(desired).BuildAsync());
                    error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
                    _output.WriteLine(error.Message);
                }
                await using var next = invalid ? await files.StartAsync() : await files.Builder().AddDatabase(desired).BuildAsync();
                await using var reader = await GraphFiles.SessionAsync(next);
                var after = await GraphFiles.ReadAsync(reader);

                // Assert
                (await IdentitiesAsync(reader)).ShouldBe(data);
                (await GraphFiles.RowsAsync(reader, "SHOW CONSTRAINTS")).Select(row => row[4]).Order().ShouldBe(localRules.Order());
                if (invalid)
                {
                    after.Type.ToString().ShouldBe(before.Type.ToString());
                    Indexes(after).ShouldBe(Indexes(before));
                    after.Owned.SetEquals(before.Owned).ShouldBeTrue();
                    continue;
                }

                var type = desired.Statements[0].GraphType!;
                var expected = type.Nodes.Select(node => ("NODE TYPE", node.Label))
                    .Concat(type.Edges.Select(edge => ("EDGE TYPE", edge.Type)))
                    .Concat(desired.Statements.Skip(1).Select(index => ("INDEX", index.Name!)));
                after.Owned.SetEquals(expected).ShouldBeTrue();
                var combined = type with
                {
                    Operation = before.Type.Operation,
                    IsClosed = before.Type.IsClosed,
                    Nodes = [.. type.Nodes, .. before.Type.Nodes.Where(node => !before.Owned.Contains(("NODE TYPE", node.Label)))],
                    Edges = [.. type.Edges, .. before.Type.Edges.Where(edge => !before.Owned.Contains(("EDGE TYPE", edge.Type)))]
                };
                after.Type.ToString().ShouldBe(combined.ToString());
                var local = before.Indexes.Where(index => !before.Owned.Contains(("INDEX", index.Name!)));
                Indexes(after).ShouldBe(local.Concat(desired.Statements.Skip(1)).Select(index => index.ToString()).Order().ToArray());
                GraphSchemaComparison.Compare(desired, after).ShouldBeEmpty();
            }
        }
    }

    private static GraphSchema Declare(Random random, bool invalid)
        => GraphSchema.Create("people", graph =>
        {
            graph.Node("Item", node =>
            {
                bool exact = random.Next(2) == 1;
                bool text = random.Next(2) == 1;
                if (!invalid && !exact && !text) { return; }
                var value = node.Property("Value").StringType();
                if (invalid) { value.NotNull(); }
                if (exact) { node.Index("Item_Value").Exact("Value"); }
                if (text) { node.Index("Item_Value_Text").Text("Value"); }
            });
            for (int i = 0; i < 3; i++)
            {
                if (random.Next(2) == 0) { continue; }
                graph.Node("N" + i, node =>
                {
                    if (random.Next(2) == 0) { return; }
                    node.Property("Value").StringType();
                    node.Index("search" + i).FullText("Value");
                });
                if (random.Next(2) == 1) { graph.Edge("R" + i, "Item", "N" + i); }
            }
        });

    private static string[] Indexes(GraphSchemaState state)
        => state.Indexes.Select(index => index.ToString()).Order().ToArray();

    private static async Task<string[]> IdentitiesAsync(GraphDatabaseSession session)
    {
        var nodes = await GraphFiles.RowsAsync(session, "MATCH (n) RETURN elementId(n), n.tag");
        var edges = await GraphFiles.RowsAsync(session, "MATCH (a)-[e]->(b) RETURN elementId(a), elementId(e), elementId(b)");
        return nodes.Concat(edges).Select(row => string.Join("|", row)).Order().ToArray();
    }
}
