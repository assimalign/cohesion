using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Schema.Tests;

public sealed class GraphSchemaTests
{
    private sealed record Person(string Name, string? Email);
    private sealed record Knows(int Since);

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - The people declaration runs in order in an empty database")]
    public async Task Create_People_ShouldAddTypesBeforeIndexes()
    {
        // Arrange
        var schema = GraphSchema.Create("people", schema =>
        {
            schema.Node<Person>("Person", node =>
            {
                node.Required(person => person.Name);
                node.Property(person => person.Email);
                node.Index(person => person.Email);
            });
            schema.Edge<Knows>("KNOWS", "Person", "Person", edge =>
            {
                edge.Property(knows => knows.Since);
            });
        });

        // Act
        await using var engine = GraphDatabaseEngine.Create("local", new());
        var database = await engine.CreateDatabaseAsync(schema.Name, CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (var statement in schema.Statements)
        {
            await session.ExecuteAsync(statement.ToString(), cancellationToken: CancellationToken.None);
        }

        // Assert
        schema.Name.ToString().ShouldBe("people");
        schema.Statements.Select(statement => statement.ToString()).ShouldBe(new[]
        {
            """ALTER CURRENT GRAPH TYPE ADD {(:"Person" => {"Email" :: STRING, "Name" :: STRING NOT NULL}), (:"Person")-[:"KNOWS" => {"Since" :: INT32 NOT NULL}]->(:"Person")}""",
            """CREATE INDEX "Person_Email" FOR ("n":"Person") ON ("n"."Email")"""
        });
        AssertRoundTrip(schema);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - An empty declaration does not create a graph type")]
    public void Create_Empty_ShouldHaveNoStatements()
    {
        // Arrange
        GraphSchemaBuilder? kept = null;

        // Act
        var schema = GraphSchema.Create("empty", builder => kept = builder);
        kept!.Node<Person>("Late", node => node.Index(p => p.Name));

        // Assert
        schema.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Quoted names, forward references and propertyless edges round trip")]
    public void Create_QuotedNames_ShouldPreserveBothEndpointLabels()
    {
        // Arrange
        const string label = "Zoë \"A\"";

        // Act
        var schema = GraphSchema.Create("names", builder =>
        {
            builder.Edge("works for", label, "MATCH");
            builder.Node<Person>(label, node => node.Index(p => p.Name));
            builder.Node<Person>("MATCH", node => node.Property(p => p.Email));
        });

        // Assert
        schema.Statements.Select(statement => statement.ToString()).ShouldBe(new[]
        {
            """"ALTER CURRENT GRAPH TYPE ADD {(:"MATCH" => {"Email" :: STRING}), (:"Zoë ""A""" => {"Name" :: STRING}), (:"Zoë ""A""")-[:"works for" =>]->(:"MATCH")}"""",
            """"CREATE INDEX "Zoë ""A""_Name" FOR ("n":"Zoë ""A""") ON ("n"."Name")""""
        });
        AssertRoundTrip(schema);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Required strengthens earlier mentions and survives later mentions")]
    public void Create_RepeatedMembers_ShouldKeepOneRequiredProperty()
    {
        // Arrange
        var schema = GraphSchema.Create("mentions", builder =>
        {
            builder.Node<Person>("P", node =>
            {
                node.Index(p => p.Email);
                node.Required(p => p.Email);
                node.Property(p => p.Email);
            });
            builder.Edge<Person>("R", "P", "P", edge =>
            {
                edge.Required(p => p.Email);
                edge.FullTextIndex(p => p.Email);
                edge.Property(p => p.Email);
            });
        });

        // Act
        var graph = schema.Statements[0].GraphType!;

        // Assert
        var expected = new GqlGraphPropertyType("Email", GqlSchemaPropertyType.String, true);
        graph.Nodes.Single().Properties.ShouldHaveSingleItem().ShouldBe(expected);
        graph.Edges.Single().Properties.ShouldHaveSingleItem().ShouldBe(expected);
        AssertRoundTrip(schema);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Index statements follow calls across nested declarations")]
    public void Create_NestedConfiguration_ShouldKeepTheOrderOfIndexCalls()
    {
        // Arrange
        var schema = GraphSchema.Create("directory", builder => builder.Node<Person>("Person", node =>
        {
            node.Index(p => p.Name);
            builder.Node<Person>("Author", author => author.TextIndex(p => p.Email));
            node.Index(p => p.Email);
        }));

        // Act
        var names = schema.Statements.Skip(1).Select(index => index.Name);

        // Assert
        names.ShouldBe(new[] { "Person_Name", "Author_Email_Text", "Person_Email" });
        AssertRoundTrip(schema);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Each callback closes its declaration and all statement lists resist mutation")]
    public void Create_RetainedBuilders_ShouldKeepEveryListImmutable()
    {
        // Arrange
        GraphSchemaBuilder? graph = null;
        GraphNodeBuilder<Person>? node = null;
        GraphEdgeBuilder<Person>? edge = null;
        Expression<Func<Person, string?>>[] fields = [p => p.Email];

        // Act
        var schema = GraphSchema.Create("snapshots", builder =>
        {
            graph = builder;
            builder.Node<Person>("P", n =>
            {
                node = n;
                n.FullTextIndex(fields);
            });
            node!.Required(p => p.Email);
            node.Index(p => p.Name);
            fields[0] = p => p.Name;
            builder.Edge<Person>("R", "P", "P", e =>
            {
                edge = e;
                e.Property(p => p.Email);
            });
            edge!.Required(p => p.Email);
            edge.FullTextIndex(p => p.Name);
        });
        graph!.Edge("Late", "P", "P");
        node!.Property(p => p.Name);
        edge!.Property(p => p.Name);

        // Assert
        schema.Statements.Count.ShouldBe(2);
        var type = schema.Statements[0].GraphType!;
        var member = new GqlGraphPropertyType("Email", GqlSchemaPropertyType.String, false);
        type.Nodes.Single().Properties.ShouldHaveSingleItem().ShouldBe(member);
        type.Edges.Single().Properties.ShouldHaveSingleItem().ShouldBe(member);
        var fullText = schema.Statements[1].FullText!;
        fullText.Properties.ShouldHaveSingleItem().ShouldBe("Email");
        AssertReadOnly(schema.Statements);
        AssertReadOnly(type.Nodes);
        AssertReadOnly(type.Edges);
        AssertReadOnly(type.Nodes[0].Properties);
        AssertReadOnly(type.Edges[0].Properties);
        AssertReadOnly(fullText.Properties);
        AssertReadOnly(fullText.LabelsOrTypes);
    }

    private static void AssertReadOnly<T>(IReadOnlyList<T> items)
    {
        if (items is IList<T> list)
        {
            Should.Throw<NotSupportedException>(() => list[0] = default!);
        }
    }

    internal static void AssertRoundTrip(GraphSchema schema)
    {
        foreach (var command in schema.Statements)
        {
            AssertRoundTrip(command);
        }
    }

    internal static void AssertRoundTrip(GqlSchemaCommand command)
    {
        string text = command.ToString();
        var statement = new GqlQueryParser().Parse(text).ShouldBeOfType<GqlQueryStatement>();
        statement.Diagnostics.ShouldBeEmpty();
        statement.GqlExpression.SchemaCommand.ShouldNotBeNull().ToString().ShouldBe(text);
    }
}
