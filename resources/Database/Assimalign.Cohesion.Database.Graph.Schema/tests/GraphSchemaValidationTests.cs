using System;
using System.Linq;
using System.Linq.Expressions;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Schema.Tests;

public sealed class GraphSchemaValidationTests
{
    private sealed record Row(string Name, string? A_B, string B, int Count, Guid Id);

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Forward references, duplicate names and bad members report in declaration order")]
    public void Create_MultipleErrors_ShouldKeepEachDiagnosticInPlace()
    {
        // Arrange
        string[] messages =
        [
            "Edge 'R' has no declared source node 'Missing'.",
            "Property 'Id' of edge 'R' is a Guid. A graph property cannot store that type.",
            "Relationship type 'R' is declared more than once.",
            "Edge 'R' has no declared target node 'Other'.",
            "Node label 'P' is declared more than once.",
            "Index 'P_Name' is declared more than once.",
            "Property 'Id' of node 'P' is a Guid. A graph property cannot store that type."
        ];

        // Act
        var failure = Should.Throw<GraphSchemaException>(() => GraphSchema.Create("errors", builder =>
        {
            builder.Edge<Row>("R", "Missing", "P", edge => edge.Required(row => row.Id));
            builder.Edge("R", "P", "Other");
            builder.Node<Row>("P", node => node.Index(row => row.Name));
            builder.Node<Row>("P", node =>
            {
                node.Index(row => row.Name);
                node.Property(row => row.Id);
            });
        }));

        // Assert
        failure.Diagnostics.Select(item => item.Message).ShouldBe(messages);
        failure.Diagnostics.ShouldAllBe(item => item.Code == "CG03101" && item.Severity == DiagnosticSeverity.Error);
        failure.Message.ShouldBe(string.Join(Environment.NewLine, messages));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Repetition and different underscore boundaries collide by final index name")]
    public void Create_DuplicateIndexes_ShouldReportBothCollisions()
    {
        // Arrange
        string[] messages =
        [
            "Index 'P_Name_Text' is declared more than once.",
            "Index 'P_A_B' is declared more than once."
        ];

        // Act
        var failure = Should.Throw<GraphSchemaException>(() => GraphSchema.Create("indexes", builder =>
        {
            builder.Node<Row>("P", node =>
            {
                node.TextIndex(row => row.Name);
                node.TextIndex(row => row.Name);
                node.Index(row => row.A_B);
            });
            builder.Node<Row>("P_A", node => node.Index(row => row.B));
        }));

        // Assert
        failure.Diagnostics.Select(item => item.Message).ShouldBe(messages);
        failure.Message.ShouldBe(string.Join(Environment.NewLine, messages));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Null and blank names and null callbacks fail at the call")]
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
            Should.Throw<ArgumentNullException>(() => builder.Node<Row>(null!, _ => { })).ParamName.ShouldBe("label");
            Should.Throw<ArgumentException>(() => builder.Node<Row>(" ", _ => { })).ParamName.ShouldBe("label");
            Should.Throw<ArgumentNullException>(() => builder.Node<Row>("P", null!)).ParamName.ShouldBe("configure");
            Should.Throw<ArgumentNullException>(() => builder.Edge<Row>("R", "P", "P", null!)).ParamName.ShouldBe("configure");
            Should.Throw<ArgumentNullException>(() => builder.Edge(null!, "P", "P")).ParamName.ShouldBe("type");
            Should.Throw<ArgumentNullException>(() => builder.Edge("R", null!, "P")).ParamName.ShouldBe("source");
            Should.Throw<ArgumentNullException>(() => builder.Edge("R", "P", null!)).ParamName.ShouldBe("target");
            Should.Throw<ArgumentException>(() => builder.Edge<Row>("", "P", "P", _ => { })).ParamName.ShouldBe("type");
            Should.Throw<ArgumentException>(() => builder.Edge<Row>("R", " ", "P", _ => { })).ParamName.ShouldBe("source");
            Should.Throw<ArgumentException>(() => builder.Edge<Row>("R", "P", "\t", _ => { })).ParamName.ShouldBe("target");
        });

        // Assert
        schema.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - A selector must name a direct field or property without running the getter")]
    public void Property_IndirectSelectors_ShouldRefuseWithoutInvokingThem()
    {
        // Arrange
        var other = new Source();

        // Act
        var schema = GraphSchema.Create("db", builder => builder.Node<Source>("N", node =>
        {
            Should.Throw<ArgumentNullException>(() => node.Property(null!)).ParamName.ShouldBe("selector");
            Should.Throw<ArgumentNullException>(() => node.Required(null!)).ParamName.ShouldBe("selector");
            Should.Throw<ArgumentNullException>(() => node.Index(null!)).ParamName.ShouldBe("selector");
            Should.Throw<ArgumentNullException>(() => node.TextIndex(null!)).ParamName.ShouldBe("selector");
            Should.Throw<ArgumentNullException>(() => node.PointIndex(null!)).ParamName.ShouldBe("selector");
            Should.Throw<ArgumentException>(() => node.Property(x => x)).ParamName.ShouldBe("selector");
            Should.Throw<ArgumentException>(() => node.Property(x => other.Name)).ParamName.ShouldBe("selector");
            Should.Throw<ArgumentException>(() => node.Property(x => x.Name.Length)).ParamName.ShouldBe("selector");
            Should.Throw<ArgumentException>(() => node.Index(x => (long)x.Count)).ParamName.ShouldBe("selector");
            Should.Throw<ArgumentException>(() => node.Required(x => x.Count + 1)).ParamName.ShouldBe("selector");
            Should.Throw<ArgumentException>(() => node.TextIndex(x => x.Name.Trim())).ParamName.ShouldBe("selector");
            node.Property(x => x.Name);
            node.Property(x => x.Count);
        }));

        // Assert
        schema.Statements.Single().ToString().ShouldBe("""ALTER CURRENT GRAPH TYPE ADD {(:"N" => {"Count" :: INT32 NOT NULL, "Name" :: STRING})}""");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Invalid full-text selections reject the entire call")]
    public void FullTextIndex_InvalidArguments_ShouldNotDeclarePartialFields()
    {
        // Arrange
        Expression<Func<Row, string?>> name = row => row.Name;

        // Act
        var schema = GraphSchema.Create("db", builder =>
        {
            builder.Node<Row>("P", _ => { });
            builder.Edge<Row>("R", "P", "P", edge =>
            {
                Should.Throw<ArgumentNullException>(() => edge.FullTextIndex(analyzer: null!, name)).ParamName.ShouldBe("analyzer");
                Should.Throw<ArgumentException>(() => edge.FullTextIndex(" ", name)).ParamName.ShouldBe("analyzer");
                Should.Throw<ArgumentNullException>(() => edge.FullTextIndex(selectors: null!)).ParamName.ShouldBe("selectors");
                Should.Throw<ArgumentNullException>(() => edge.FullTextIndex(name, null!)).ParamName.ShouldBe("selectors");
                Should.Throw<ArgumentException>(() => edge.FullTextIndex()).ParamName.ShouldBe("selectors");
                Should.Throw<ArgumentException>(() => edge.FullTextIndex("simple", name, row => row.Name)).ParamName.ShouldBe("selectors");
                Should.Throw<ArgumentException>(() => edge.FullTextIndex(name, row => row.Name.ToLower())).ParamName.ShouldBe("selectors");
            });
        });

        // Assert
        schema.Statements.Single().GraphType!.Edges.Single().Properties.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Vector bounds on calls and engine-defined limits stay separate")]
    public void VectorIndex_InvalidArguments_ShouldAllowEngineDefinedLimits()
    {
        // Arrange
        string label = new('Z', 512);

        // Act
        var schema = GraphSchema.Create("db", builder => builder.Node<Source>(label, node =>
        {
            Should.Throw<ArgumentOutOfRangeException>(() => node.VectorIndex(x => x.Vector, 0)).ParamName.ShouldBe("dimension");
            Should.Throw<ArgumentOutOfRangeException>(() => node.VectorIndex(x => x.Vector, 2, (GraphVectorSimilarity)2)).ParamName.ShouldBe("similarity");
            Should.Throw<ArgumentNullException>(() => node.VectorIndex(null!, 1)).ParamName.ShouldBe("selector");
            node.VectorIndex(x => x.Vector, int.MaxValue);
            node.FullTextIndex("reader's choice", x => x.Name);
        }));

        // Assert
        schema.Statements[1].Dimension.ShouldBe(int.MaxValue);
        schema.Statements[2].FullText!.Analyzer.ShouldBe("reader's choice");
        GraphSchemaTests.AssertRoundTrip(schema.Statements[0]);
        GraphSchemaTests.AssertRoundTrip(schema.Statements[2]);
        var oversized = new GqlQueryParser().Parse(schema.Statements[1].ToString()).ShouldBeOfType<GqlQueryStatement>();
        oversized.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG00002");
    }

    private sealed class Source
    {
        public int Count = 3;
        public string Name => throw new InvalidOperationException();
        public DatabaseVector? Vector => null;
    }
}
