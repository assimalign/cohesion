using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Schema.Tests;

public sealed class GraphSchemaTests
{
    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Create: Should add graph types before indexes in an empty database")]
    public async Task Create_People_ShouldAddTypesBeforeIndexes()
    {
        // Arrange
        var schema = GraphSchema.Create("people", schema =>
        {
            schema.Node("Person", node =>
            {
                node.Property("Name").StringType().NotNull();
                node.Property("Email").StringType();
                node.Index("Person_Email").Exact("Email");
            });
            schema.Edge("KNOWS", "Person", "Person", edge =>
            {
                edge.Property("Since").Int32Type().NotNull();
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

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Create: Should emit no statements for an empty declaration")]
    public void Create_Empty_ShouldHaveNoStatements()
    {
        // Arrange
        GraphSchemaBuilder? kept = null;

        // Act
        var schema = GraphSchema.Create("empty", builder => kept = builder);
        kept!.Node("Late", node => node.Property("Name").StringType());

        // Assert
        schema.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Create: Should preserve quoted names and forward references on a propertyless edge")]
    public void Create_QuotedNames_ShouldPreserveBothEndpointLabels()
    {
        // Arrange
        const string label = "Zoë \"A\"";

        // Act
        var schema = GraphSchema.Create("names", builder =>
        {
            builder.Edge("works for", label, "MATCH");
            builder.Node(label, node =>
            {
                node.Property("Given \"Name\"").StringType();
                node.Index("by \"Name\"").Exact("Given \"Name\"");
            });
            builder.Node("MATCH", node => node.Property("Email").StringType());
        });

        // Assert
        schema.Statements.Select(statement => statement.ToString()).ShouldBe(new[]
        {
            """"ALTER CURRENT GRAPH TYPE ADD {(:"MATCH" => {"Email" :: STRING}), (:"Zoë ""A""" => {"Given ""Name""" :: STRING}), (:"Zoë ""A""")-[:"works for" =>]->(:"MATCH")}"""",
            """"CREATE INDEX "by ""Name""" FOR ("n":"Zoë ""A""") ON ("n"."Given ""Name""")""""
        });
        AssertRoundTrip(schema);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - NotNull: Should require a property regardless of type and index call order")]
    public void NotNull_RepeatedCalls_ShouldKeepOneRequiredProperty()
    {
        // Arrange
        var schema = GraphSchema.Create("mentions", builder =>
        {
            builder.Node("P", node =>
            {
                node.Index("Lookup").Exact("Email");
                node.Property("Email").NotNull().StringType().NotNull();
            });
            builder.Edge("R", "P", "P", edge =>
            {
                edge.Property("Email").StringType().NotNull();
                edge.Index("lookup").FullText("Email");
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

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Index: Should preserve declaration order across nested callbacks")]
    public void Create_NestedConfiguration_ShouldKeepTheOrderOfIndexCalls()
    {
        // Arrange
        var schema = GraphSchema.Create("directory", builder => builder.Node("Person", node =>
        {
            var first = node.Index("Person_Name");
            builder.Node("Author", author =>
            {
                author.Property("Email").StringType();
                author.Index("Author_Email_Text").Text("Email");
            });
            node.Property("Name").StringType();
            node.Property("Email").StringType();
            node.Index("Person_Email").Exact("Email");
            first.Exact("Name");
        }));

        // Act
        var names = schema.Statements.Skip(1).Select(index => index.Name);

        // Assert
        names.ShouldBe(new[] { "Person_Name", "Author_Email_Text", "Person_Email" });
        AssertRoundTrip(schema);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - FullText: Should distinguish two property names from an analyzer and an array")]
    public void FullText_TwoArguments_ShouldKeepPropertiesAndAnalyzerSeparate()
    {
        // Arrange
        var schema = GraphSchema.Create("search", builder =>
        {
            builder.Node("N", node =>
            {
                node.Property("a").StringType();
                node.Property("b").StringType();
                node.Index("plain").FullText("a", "b");
                node.Index("custom").FullText("english", ["a", "b"]);
            });
            builder.Edge("R", "N", "N", edge =>
            {
                edge.Property("a").StringType();
                edge.Property("b").StringType();
                edge.Index("links").FullText("a", "b");
                edge.Index("notes").FullText("english", ["a", "b"]);
            });
        });

        // Act
        var indexes = schema.Statements.Skip(1).Select(command => command.FullText!).ToArray();

        // Assert
        indexes.Select(index => index.Analyzer).ShouldBe(new[] { "simple", "english", "simple", "english" });
        foreach (var index in indexes) { index.Properties.ShouldBe(new[] { "a", "b" }); }
        AssertRoundTrip(schema);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Create: Should freeze each element and every statement collection")]
    public void Create_RetainedBuilders_ShouldKeepEveryListImmutable()
    {
        // Arrange
        GraphSchemaBuilder? graph = null;
        GraphNodeBuilder? node = null;
        GraphEdgeBuilder? edge = null;
        GraphPropertyBuilder? property = null;
        GraphNodeIndexBuilder? nodeIndex = null;
        GraphEdgeIndexBuilder? edgeIndex = null;
        string[] fields = ["Email"];

        // Act
        var schema = GraphSchema.Create("snapshots", builder =>
        {
            graph = builder;
            builder.Node("P", n =>
            {
                node = n;
                property = n.Property("Email").StringType();
                nodeIndex = n.Index("search");
                nodeIndex.FullText(fields);
                fields[0] = "Name";
            });
            property!.NotNull().Int32Type();
            nodeIndex!.Exact("Name");
            node!.Property("Name").StringType();
            node.Index("late").Text("Name");
            builder.Edge("R", "P", "P", e =>
            {
                edge = e;
                e.Property("Email").StringType();
                edgeIndex = e.Index("links");
                edgeIndex.FullText("Email");
            });
            edge!.Property("Email").StringType().NotNull();
            edge.Index("late").FullText("Name");
            edgeIndex!.Point("Name");
        });
        graph!.Edge("Late", "P", "P");
        node!.Property("Name").StringType();
        edge!.Property("Name").StringType();

        // Assert
        schema.Statements.Count.ShouldBe(3);
        schema.Statements[2].FullText!.Properties.ShouldHaveSingleItem().ShouldBe("Email");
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
