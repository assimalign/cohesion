using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Internal;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests;

public sealed class GraphSchemaRestartTests
{
    private sealed record Person(string Name, string? Email, int Age);
    private sealed record Document(string Title, string Body, GraphPoint? Point, DatabaseVector? V);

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
            graph.Node<Person>("Person", node =>
            {
                if (requireEmail)
                {
                    node.Property(person => person.Name);
                    node.Required(person => person.Email);
                }
                else { node.Index(person => person.Name); }
                if (age) { node.Property(person => person.Age); }
            });
            if (visitor) { graph.Node<Person>("Visitor", node => node.Property(person => person.Name)); }
            if (unused) { graph.Node<Person>("Unused", _ => { }); }
            graph.Node<Person>(place, _ => { });
            graph.Edge("KNOWS", "Person", target);
        });

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - A second start changes no file and emits no provisioning event")]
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

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Changing versions validate stored data atomically and preserve nodes and edges")]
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

    private static GraphSchema Documents(bool indexed, string analyzer = "simple", int dimension = 2,
        GraphVectorSimilarity similarity = GraphVectorSimilarity.Cosine)
        => GraphSchema.Create("people", graph =>
        {
            graph.Node<Document>("Doc", node =>
            {
                node.Property(d => d.Title);
                node.Property(d => d.Body);
                node.Property(d => d.Point);
                node.Property(d => d.V);
                if (!indexed) { return; }
                node.Index(d => d.Title);
                node.TextIndex(d => d.Body);
                node.FullTextIndex(analyzer, d => d.Title, d => d.Body);
                node.PointIndex(d => d.Point);
                node.VectorIndex(d => d.V, dimension, similarity);
            });
            graph.Edge<Document>("CITES", "Doc", "Doc", edge =>
            {
                edge.Property(d => d.Title);
                edge.Property(d => d.Point);
                edge.Property(d => d.V);
                if (!indexed) { return; }
                edge.FullTextIndex(d => d.Title);
                edge.PointIndex(d => d.Point);
                edge.VectorIndex(d => d.V, 3);
            });
        });

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Every index kind survives restart and only changed options cause replacement")]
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
