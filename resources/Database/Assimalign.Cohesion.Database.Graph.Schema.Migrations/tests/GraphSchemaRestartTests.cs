using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Internal;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests.TestObjects;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests;

public sealed class GraphSchemaRestartTests
{
    private readonly ITestOutputHelper _output;

    public GraphSchemaRestartTests(ITestOutputHelper output) => _output = output;

    // Observe the comparison in a preceding read-only callback. The Schema callback does
    // the actual work, and a fresh read checks that it reached a fixed point.
    private async Task<GraphSchemaState> ApplyAsync(GraphFiles files, string step, GraphSchema schema, bool expectCurrent = false)
    {
        await using var engine = await files.StartAsync(database => database.Script(async (session, token) =>
        {
            var before = await GraphSchemaState.ReadAsync(session, token);
            var changes = GraphSchemaComparison.Compare(schema, before);
            if (expectCurrent) { changes.ShouldBeEmpty(); }
            _output.WriteLine($"{step} [{changes.Count}]");
            foreach (string change in changes) { _output.WriteLine(change); }
            return [];
        }).Schema(schema));
        await using var session = await GraphFiles.SessionAsync(engine);
        var after = await GraphFiles.ReadAsync(session);
        GraphSchemaComparison.Compare(schema, after).ShouldBeEmpty();
        return after;
    }

    private static GraphSchema People(bool visitor = false, bool age = false, bool requireEmail = false,
        bool unused = true, string place = "Place", string target = "Person")
        => GraphSchema.Create("people", graph =>
        {
            graph.Node("Person", node =>
            {
                node.Property("Name").StringType();
                if (requireEmail) { node.Property("Email").StringType().NotNull(); }
                else { node.Index("Person_Name").Exact("Name"); }
                if (age) { node.Property("Age").Int32Type().NotNull(); }
            });
            if (visitor) { graph.Node("Visitor", node => node.Property("Name").StringType()); }
            if (unused) { graph.Node("Unused", _ => { }); }
            graph.Node(place, _ => { });
            graph.Edge("KNOWS", "Person", target);
        });

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - BuildAsync: Should leave files and provisioning events alone on a second start")]
    public async Task BuildAsync_SameDeclaration_ShouldLeaveTheFilesAlone()
    {
        // Arrange
        using var files = new GraphFiles();
        var schema = People();
        await using (var first = await files.Builder().AddDatabase(schema).BuildAsync())
        {
            await using var session = await GraphFiles.SessionAsync(first);
            await session.ExecuteAsync("INSERT (:Person {Name:'Ada'})");
        }
        var source = EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Graph");
        using var events = new EventSourceRecorder(source, EventLevel.Informational);
        IReadOnlyList<(string Path, long Length, DateTime Written)> before = [];
        IReadOnlyList<(string Path, long Length, DateTime Written)> after = [];

        // Act
        await using var again = await files.Builder("quiet").AddDatabase("people", database => database
            .Script((_, _) => { before = files.Snapshot(); return GraphFiles.Statements(); })
            .Schema(schema)
            .Script((_, _) => { after = files.Snapshot(); return GraphFiles.Statements(); })).BuildAsync();

        // Assert
        before.Count.ShouldBe(3);
        after.ShouldBe(before);
        events.Events.ShouldNotContain(e => e.EventId == 20 && Equals(e.Payload![0], "quiet"));
        await using var reader = await GraphFiles.SessionAsync(again);
        (await GraphFiles.RowsAsync(reader, "MATCH (n:Person) RETURN n.Name")).ShouldHaveSingleItem()[0].ShouldBe("Ada");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - BuildAsync: Should preserve nodes and edges across successful and refused type changes")]
    public async Task BuildAsync_ChangingElements_ShouldKeepTheDataAcrossVersions()
    {
        // Arrange
        using var files = new GraphFiles();
        var first = People();
        var typed = People(visitor: true, age: true);
        await ApplyAsync(files, "first", first);
        await using (var engine = await files.StartAsync())
        {
            await using var writer = await GraphFiles.SessionAsync(engine);
            await writer.ExecuteAsync("INSERT (:Person {Name:'Ada', Age:36})-[:VISITS]->(:Place), (:Visitor {Name:'Eve'})");
            (await GraphFiles.RowsAsync(writer, "MATCH (p:Person) RETURN p.Age")).ShouldHaveSingleItem()[0].ShouldBe(36L);
        }

        // Act
        await ApplyAsync(files, "repeat", first, expectCurrent: true);
        await ApplyAsync(files, "over existing nodes", People(visitor: true));
        var before = await ApplyAsync(files, "convert", typed);
        var failure = await Should.ThrowAsync<DatabaseException>(() => ApplyAsync(files, "required",
            People(visitor: true, age: true, requireEmail: true, unused: false)));
        _output.WriteLine(failure.Message);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        failure.Message.ShouldContain("Email");
        var after = await ApplyAsync(files, "resume", typed, expectCurrent: true);
        after.Type.ToString().ShouldBe(before.Type.ToString());
        after.Indexes.Select(index => index.ToString()).ShouldBe(before.Indexes.Select(index => index.ToString()));
        await using (var engine = await files.StartAsync())
        {
            await using var reader = await GraphFiles.SessionAsync(engine);
            (await GraphFiles.RowsAsync(reader, "MATCH (p:Person) RETURN p.Age, p.Name, p.Email"))
                .ShouldHaveSingleItem().ShouldBe(new object?[] { 36, "Ada", null });
        }
        await ApplyAsync(files, "remove", People(true, true, unused: false));
        await ApplyAsync(files, "rename", People(true, true, unused: false, place: "Town"));
        await ApplyAsync(files, "endpoint", People(true, true, unused: false, place: "Town", target: "Town"));
        var restored = await ApplyAsync(files, "older", first);
        restored.Type.Nodes.Select(node => node.Label).Order().ShouldBe(["Person", "Place", "Unused"]);
        await using var old = await files.StartAsync();
        await using var session = await GraphFiles.SessionAsync(old);
        (await GraphFiles.RowsAsync(session, "MATCH (p:Person)-[:VISITS]->(:Place) RETURN p.Name, p.Age"))
            .ShouldHaveSingleItem().ShouldBe(new object?[] { "Ada", 36 });
        (await GraphFiles.RowsAsync(session, "MATCH (v:Visitor) RETURN v.Name")).ShouldHaveSingleItem()[0].ShouldBe("Eve");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Compare: Should keep Person_Email by name and replace it on rename")]
    public async Task Compare_ExistingPersonEmail_ShouldOnlyDropAndCreateForANewName()
    {
        // Arrange
        using var files = new GraphFiles();
        static GraphSchema Declare(string name) => GraphSchema.Create("people", graph =>
            graph.Node("Person", node =>
            {
                node.Property("Email").StringType();
                node.Index(name).Exact("Email");
            }));
        var same = Declare("Person_Email");
        var renamed = Declare("by_email");

        // Seed the owned definitions from their GQL independently of the declaration builder.
        await using (var first = await files.StartAsync(database => database.Script((_, _) => GraphFiles.Statements(
            """ALTER CURRENT GRAPH TYPE ADD {(:"Person" => {"Email" :: STRING})}""",
            """CREATE INDEX "Person_Email" FOR ("n":"Person") ON ("n"."Email")"""))))
        {
            await using var writer = await GraphFiles.SessionAsync(first);
            await writer.ExecuteAsync("INSERT (:Person {Email:'ada@example.org'})");
        }

        // Act
        await using (var verified = await files.StartAsync(database =>
        {
            database.Provisioning = GraphProvisioningMode.Verify;
            database.Schema(same);
        }))
        {
            await using var reader = await GraphFiles.SessionAsync(verified);
            var state = await GraphFiles.ReadAsync(reader);
            state.Owned.ShouldContain(("INDEX", "Person_Email"));
            GraphSchemaComparison.Compare(same, state).ShouldBeEmpty();
            GraphSchemaComparison.Compare(renamed, state).ShouldBe(new[]
            {
                "DROP INDEX \"Person_Email\"",
                """CREATE INDEX "by_email" FOR ("n":"Person") ON ("n"."Email")"""
            });
        }
        await using var applied = await files.Builder().AddDatabase(renamed).BuildAsync();
        await using var session = await GraphFiles.SessionAsync(applied);
        var after = await GraphFiles.ReadAsync(session);

        // Assert
        after.Indexes.ShouldHaveSingleItem().Name.ShouldBe("by_email");
        after.Owned.ShouldContain(("INDEX", "by_email"));
        after.Owned.ShouldNotContain(("INDEX", "Person_Email"));
        GraphSchemaComparison.Compare(renamed, after).ShouldBeEmpty();
        (await GraphFiles.RowsAsync(session, "MATCH (p:Person {Email:'ada@example.org'}) RETURN p.Email"))
            .ShouldHaveSingleItem()[0].ShouldBe("ada@example.org");
    }

    private static GraphSchema Documents(bool indexed, string analyzer = "simple", int dimension = 2,
        GraphVectorSimilarity similarity = GraphVectorSimilarity.Cosine)
        => GraphSchema.Create("people", graph =>
        {
            graph.Node("Doc", node =>
            {
                node.Property("Title").StringType();
                node.Property("Body").StringType();
                node.Property("Point").PointType();
                node.Property("V").VectorType();
                if (!indexed) { return; }
                node.Index("by_title").Exact("Title");
                node.Index("body_text").Text("Body");
                node.Index("documents").FullText(analyzer, ["Title", "Body"]);
                node.Index("places").Point("Point");
                node.Index("similar").Vector("V", dimension, similarity);
            });
            graph.Edge("CITES", "Doc", "Doc", edge =>
            {
                edge.Property("Title").StringType();
                edge.Property("Point").PointType();
                edge.Property("V").VectorType();
                if (!indexed) { return; }
                edge.Index("citations").FullText("Title");
                edge.Index("sources").Point("Point");
                edge.Index("related").Vector("V", 3);
            });
        });

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - BuildAsync: Should recover all index kinds and replace only changed options")]
    public async Task BuildAsync_IndexChanges_ShouldConvergeAfterEachStart()
    {
        // Arrange
        using var files = new GraphFiles();
        var empty = Documents(false);
        var indexed = Documents(true);
        await ApplyAsync(files, "documents", empty);
        await using (var first = await files.StartAsync())
        {
            await using var session = await GraphFiles.SessionAsync(first);
            await session.ExecuteAsync("INSERT (:Doc {Title:'Ink', Body:'paper'})-[:CITES {Title:'source'}]->(:Doc {Title:'Art'})");
        }

        // Act
        var created = await ApplyAsync(files, "all indexes", indexed);
        await ApplyAsync(files, "same indexes", indexed, expectCurrent: true);
        await ApplyAsync(files, "analyzer", Documents(true, "english"));
        await ApplyAsync(files, "dimension", Documents(true, "english", 4));
        await ApplyAsync(files, "similarity", Documents(true, "english", 4, GraphVectorSimilarity.Euclidean));
        var removed = await ApplyAsync(files, "remove indexes", empty);
        var restored = await ApplyAsync(files, "restore indexes", indexed);

        // Assert
        created.Indexes.Count.ShouldBe(8);
        removed.Indexes.ShouldBeEmpty();
        restored.Indexes.Select(i => i.ToString()).Order().ShouldBe(created.Indexes.Select(i => i.ToString()).Order());
        await using var engine = await files.StartAsync();
        await using var reader = await GraphFiles.SessionAsync(engine);
        (await GraphFiles.RowsAsync(reader, "MATCH (d:Doc {Title:'Ink'})-[c:CITES]->(e:Doc) RETURN c.Title, e.Title"))
            .ShouldHaveSingleItem().ShouldBe(new object?[] { "source", "Art" });
    }
}
