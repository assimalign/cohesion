using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Schema.Tests;

public sealed class GraphSchemaValidationTests
{
    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Create: Should collect declaration errors in order across nested callbacks")]
    public void Create_MultipleErrors_ShouldKeepEachDiagnosticInPlace()
    {
        // Arrange
        string[] messages =
        [
            "Edge 'R' has no declared source node 'Missing'.",
            "Property 'Id' of edge 'R' has no type.",
            "Index 'links' on edge 'R' refers to undeclared property 'Name'.",
            "Relationship type 'R' is declared more than once.",
            "Edge 'R' has no declared target node 'Other'.",
            "Property 'Name' of node 'P' has more than one type.",
            "Property 'Name' of node 'P' is declared more than once.",
            "Index 'empty' on node 'P' has no kind.",
            "Index 'lookup' on node 'P' has more than one kind.",
            "Node label 'P' is declared more than once.",
            "Index 'links' on node 'P' repeats an index name in this graph.",
            "Property 'Id' of node 'P' has no type."
        ];

        // Act
        var failure = Should.Throw<GraphSchemaException>(() => GraphSchema.Create("errors", builder =>
        {
            builder.Edge("R", "Missing", "P", edge =>
            {
                edge.Property("Id").NotNull();
                edge.Index("links").FullText("Name", "Note");
                builder.Edge("R", "P", "Other");
                edge.Property("Note").StringType();
            });
            builder.Node("P", node =>
            {
                node.Property("Name").StringType().Int32Type();
                node.Property("Name").StringType();
                node.Index("empty");
                var index = node.Index("lookup");
                index.Exact("Name");
                index.Text("Name");
            });
            builder.Node("P", node =>
            {
                node.Property("Name").StringType();
                node.Index("links").Exact("Name");
                node.Property("Id");
            });
        }));

        // Assert
        failure.Diagnostics.Select(item => item.Message).ShouldBe(messages);
        failure.Diagnostics.ShouldAllBe(item => item.Code == "CG03101" && item.Severity == DiagnosticSeverity.Error);
        failure.Message.ShouldBe(string.Join(Environment.NewLine, messages));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Index: Should reject repeated names on the same or different elements")]
    public void Create_DuplicateIndexes_ShouldReportAllCollisions()
    {
        // Arrange
        string[] messages =
        [
            "Index 'search' on node 'P' repeats an index name in this graph.",
            "Index 'lookup' on node 'Other' repeats an index name in this graph.",
            "Index 'lookup' on edge 'R' repeats an index name in this graph."
        ];

        // Act
        var failure = Should.Throw<GraphSchemaException>(() => GraphSchema.Create("indexes", builder =>
        {
            builder.Node("P", node =>
            {
                node.Property("Name").StringType();
                node.Index("search").Text("Name");
                node.Index("search").FullText("Name");
                node.Index("lookup").Exact("Name");
            });
            builder.Node("Other", node =>
            {
                node.Property("B").StringType();
                node.Index("lookup").Exact("B");
            });
            builder.Edge("R", "P", "Other", edge =>
            {
                edge.Property("Note").StringType();
                edge.Index("lookup").FullText("Note");
            });
        }));

        // Assert
        failure.Diagnostics.Select(item => item.Message).ShouldBe(messages);
        failure.Message.ShouldBe(string.Join(Environment.NewLine, messages));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Edge: Should reject repeated types and kinds even when identical")]
    public void Edge_RepeatedDeclarations_ShouldReportEachMistake()
    {
        // Arrange
        static void Declare(GraphSchemaBuilder builder)
        {
            builder.Node("P", _ => { });
            builder.Edge("R", "P", "P", edge =>
            {
                edge.Property("Note").StringType().StringType();
                edge.Property("Note").StringType();
                var search = edge.Index("search");
                search.FullText("Note");
                search.FullText("Note");
                edge.Index("empty");
            });
        }

        // Act
        var failure = Should.Throw<GraphSchemaException>(() => GraphSchema.Create("edges", Declare));

        // Assert
        failure.Diagnostics.Select(item => item.Message).ShouldBe(new[]
        {
            "Property 'Note' of edge 'R' has more than one type.",
            "Property 'Note' of edge 'R' is declared more than once.",
            "Index 'search' on edge 'R' has more than one kind.",
            "Index 'empty' on edge 'R' has no kind."
        });
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Index: Should require every property on the indexed element with matching case")]
    public void Index_UndeclaredProperties_ShouldReportEachMissingName()
    {
        // Arrange
        static void Declare(GraphSchemaBuilder builder)
        {
            builder.Node("N", node =>
            {
                node.Index("exact").Exact("Absent");
                node.Index("search").FullText("title", "Title", "Note");
                node.Property("Title").StringType();
            });
            builder.Edge("R", "N", "N", edge =>
            {
                edge.Property("Note").StringType();
                edge.Index("vector").Vector("Absent", 2);
            });
        }

        // Act
        var failure = Should.Throw<GraphSchemaException>(() => GraphSchema.Create("db", Declare));

        // Assert
        failure.Diagnostics.Select(item => item.Message).ShouldBe(new[]
        {
            "Index 'exact' on node 'N' refers to undeclared property 'Absent'.",
            "Index 'search' on node 'N' refers to undeclared property 'title'.",
            "Index 'search' on node 'N' refers to undeclared property 'Note'.",
            "Index 'vector' on edge 'R' refers to undeclared property 'Absent'."
        });
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Index: Should reject incompatible property types before emitting statements")]
    public void Index_WrongPropertyTypes_ShouldIdentifyTheIndexAndProperty()
    {
        // Arrange
        string[] messages =
        [
            "EXACT index 'coordinates' on node 'N' cannot index property 'Location' of type POINT.",
            "EXACT index 'embedding' on node 'N' cannot index property 'V' of type VECTOR.",
            "TEXT index 'text' on node 'N' cannot index property 'Age' of type INT32.",
            "FULLTEXT index 'search' on node 'N' cannot index property 'Age' of type INT32.",
            "POINT index 'places' on node 'N' cannot index property 'V' of type VECTOR.",
            "VECTOR index 'near' on node 'N' cannot index property 'Name' of type STRING.",
            "FULLTEXT index 'notes' on edge 'R' cannot index property 'Weight' of type DECIMAL.",
            "POINT index 'points' on edge 'R' cannot index property 'Note' of type STRING.",
            "VECTOR index 'neighbors' on edge 'R' cannot index property 'Note' of type STRING."
        ];

        // Act
        var failure = Should.Throw<GraphSchemaException>(() => GraphSchema.Create("db", builder =>
        {
            builder.Node("N", node =>
            {
                node.Index("coordinates").Exact("Location");
                node.Index("embedding").Exact("V");
                node.Index("text").Text("Age");
                node.Index("search").FullText("Name", "Age");
                node.Index("places").Point("V");
                node.Index("near").Vector("Name", 3);
                node.Property("Location").PointType();
                node.Property("V").VectorType();
                node.Property("Age").Int32Type();
                node.Property("Name").StringType();
            });
            builder.Edge("R", "N", "N", edge =>
            {
                edge.Property("Note").StringType();
                edge.Property("Weight").DecimalType();
                edge.Index("notes").FullText("Weight", "Note");
                edge.Index("points").Point("Note");
                edge.Index("neighbors").Vector("Note", 3);
            });
        }));

        // Assert
        failure.Diagnostics.Select(item => item.Message).ShouldBe(messages);
        failure.Diagnostics.ShouldAllBe(item => item.Code == "CG03101");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Create: Should reject invalid names and callbacks immediately")]
    public void Create_BadArguments_ShouldIdentifyTheParameterImmediately()
    {
        // Arrange
        Action<GraphSchemaBuilder> empty = _ => { };

        // Act
        Should.Throw<ArgumentNullException>(() => GraphSchema.Create(null!, empty)).ParamName.ShouldBe("name");
        Should.Throw<ArgumentException>(() => GraphSchema.Create(" ", empty)).ParamName.ShouldBe("name");
        Should.Throw<ArgumentNullException>(() => GraphSchema.Create("db", null!)).ParamName.ShouldBe("configure");
        var schema = GraphSchema.Create("db", builder =>
        {
            Should.Throw<ArgumentNullException>(() => builder.Node(null!, _ => { })).ParamName.ShouldBe("label");
            Should.Throw<ArgumentException>(() => builder.Node(" ", _ => { })).ParamName.ShouldBe("label");
            Should.Throw<ArgumentNullException>(() => builder.Node("P", null!)).ParamName.ShouldBe("configure");
            Should.Throw<ArgumentNullException>(() => builder.Edge("R", "P", "P", null!)).ParamName.ShouldBe("configure");
            Should.Throw<ArgumentNullException>(() => builder.Edge(null!, "P", "P")).ParamName.ShouldBe("type");
            Should.Throw<ArgumentNullException>(() => builder.Edge("R", null!, "P")).ParamName.ShouldBe("source");
            Should.Throw<ArgumentNullException>(() => builder.Edge("R", "P", null!)).ParamName.ShouldBe("target");
            Should.Throw<ArgumentException>(() => builder.Edge("", "P", "P", _ => { })).ParamName.ShouldBe("type");
            Should.Throw<ArgumentException>(() => builder.Edge("R", " ", "P", _ => { })).ParamName.ShouldBe("source");
            Should.Throw<ArgumentException>(() => builder.Edge("R", "P", "\t", _ => { })).ParamName.ShouldBe("target");
        });

        // Assert
        schema.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Property and Index: Should reject null and blank names at the call")]
    public void Property_InvalidNames_ShouldIdentifyTheParameterImmediately()
    {
        // Arrange / Act
        var schema = GraphSchema.Create("db", builder =>
        {
            builder.Node("N", node =>
            {
                Should.Throw<ArgumentNullException>(() => node.Property(null!)).ParamName.ShouldBe("name");
                Should.Throw<ArgumentException>(() => node.Property(" ")).ParamName.ShouldBe("name");
                Should.Throw<ArgumentNullException>(() => node.Index(null!)).ParamName.ShouldBe("name");
                Should.Throw<ArgumentException>(() => node.Index("")).ParamName.ShouldBe("name");
                var index = node.Index("valid");
                Should.Throw<ArgumentNullException>(() => index.Exact(null!)).ParamName.ShouldBe("property");
                var blank = Should.Throw<ArgumentException>(() => index.Exact(" "));
                blank.ParamName.ShouldBe("property");
                blank.Message.ShouldContain("Index 'valid' on node 'N'", Case.Sensitive);
                Should.Throw<ArgumentNullException>(() => index.Text(null!)).ParamName.ShouldBe("property");
                Should.Throw<ArgumentException>(() => index.Text("")).ParamName.ShouldBe("property");
                Should.Throw<ArgumentNullException>(() => index.Point(null!)).ParamName.ShouldBe("property");
                index.Exact("Id");
                node.Property("Id").Int64Type();
            });
            builder.Edge("R", "N", "N", edge =>
            {
                Should.Throw<ArgumentNullException>(() => edge.Property(null!)).ParamName.ShouldBe("name");
                Should.Throw<ArgumentException>(() => edge.Property("")).ParamName.ShouldBe("name");
                Should.Throw<ArgumentNullException>(() => edge.Index(null!)).ParamName.ShouldBe("name");
                Should.Throw<ArgumentException>(() => edge.Index(" ")).ParamName.ShouldBe("name");
                var index = edge.Index("location");
                Should.Throw<ArgumentException>(() => index.Point(" ")).ParamName.ShouldBe("property");
                Should.Throw<ArgumentException>(() => index.Vector("", 1)).ParamName.ShouldBe("property");
                index.Point("Place");
                edge.Property("Place").PointType();
            });
        });

        // Assert
        schema.Statements.Skip(1).Select(command => command.Method).ShouldBe(
            new GqlIndexMethod?[] { GqlIndexMethod.Exact, GqlIndexMethod.Point });
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - FullText: Should reject the whole invalid list at the call")]
    public void FullText_InvalidArguments_ShouldNotDeclarePartialFields()
    {
        // Arrange / Act
        var schema = GraphSchema.Create("db", builder =>
        {
            builder.Node("P", _ => { });
            builder.Edge("R", "P", "P", edge =>
            {
                var index = edge.Index("notes");
                Should.Throw<ArgumentNullException>(() => index.FullText(null!, ["Name"])).ParamName.ShouldBe("analyzer");
                Should.Throw<ArgumentException>(() => index.FullText(" ", ["Name"])).ParamName.ShouldBe("analyzer");
                Should.Throw<ArgumentNullException>(() => index.FullText(properties: null!)).ParamName.ShouldBe("properties");
                Should.Throw<ArgumentNullException>(() => index.FullText("simple", properties: null!)).ParamName.ShouldBe("properties");
                Should.Throw<ArgumentNullException>(() => index.FullText(["Name", null!])).ParamName.ShouldBe("properties");
                Should.Throw<ArgumentException>(() => index.FullText("Name", " ")).ParamName.ShouldBe("properties");
                Should.Throw<ArgumentException>(() => index.FullText()).ParamName.ShouldBe("properties");
                Should.Throw<ArgumentException>(() => index.FullText("simple", [])).ParamName.ShouldBe("properties");
                Should.Throw<ArgumentException>(() => index.FullText("simple", ["Name", "Name"])).ParamName.ShouldBe("properties");
                var repeated = Should.Throw<ArgumentException>(() => index.FullText("Name", "Name"));
                repeated.ParamName.ShouldBe("properties");
                repeated.Message.ShouldContain("Full-text index 'notes' on edge 'R' repeats property 'Name'.", Case.Sensitive);
                edge.Property("Note").StringType();
                index.FullText("Note");
            });
        });

        // Assert
        schema.Statements[0].GraphType!.Edges.Single().Properties.ShouldHaveSingleItem().Name.ShouldBe("Note");
        schema.Statements[1].FullText!.Properties.ShouldHaveSingleItem().ShouldBe("Note");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Vector: Should reject invalid arguments and leave engine limits to GQL")]
    public void Vector_InvalidArguments_ShouldAllowEngineDefinedLimits()
    {
        // Arrange
        string label = new('Z', 512);

        // Act
        var schema = GraphSchema.Create("db", builder => builder.Node(label, node =>
        {
            node.Property("Vector").VectorType();
            node.Property("Name").StringType();
            var index = node.Index("nearest");
            var dimension = Should.Throw<ArgumentOutOfRangeException>(() => index.Vector("Vector", 0));
            dimension.ParamName.ShouldBe("dimension");
            dimension.Message.ShouldContain($"Vector index 'nearest' on node '{label}'", Case.Sensitive);
            Should.Throw<ArgumentOutOfRangeException>(() => index.Vector("Vector", 2, (GraphVectorSimilarity)2)).ParamName.ShouldBe("similarity");
            Should.Throw<ArgumentNullException>(() => index.Vector(null!, 1)).ParamName.ShouldBe("property");
            index.Vector("Vector", int.MaxValue);
            node.Index("search").FullText("reader's choice", ["Name"]);
        }));

        // Assert
        schema.Statements[1].Dimension.ShouldBe(int.MaxValue);
        schema.Statements[2].FullText!.Analyzer.ShouldBe("reader's choice");
        GraphSchemaTests.AssertRoundTrip(schema.Statements[0]);
        GraphSchemaTests.AssertRoundTrip(schema.Statements[2]);
        var oversized = new GqlQueryParser().Parse(schema.Statements[1].ToString()).ShouldBeOfType<GqlQueryStatement>();
        oversized.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG00002");
    }
}
