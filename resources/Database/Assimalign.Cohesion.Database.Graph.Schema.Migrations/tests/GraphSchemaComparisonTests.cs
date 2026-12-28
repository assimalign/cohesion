using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests;

public sealed class GraphSchemaComparisonTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Compare: Should preserve ad hoc elements and mode in one graph type change")]
    [InlineData(false, false, false, null)]
    [InlineData(true, false, false, """ADD {(:"A" =>)}""")]
    [InlineData(false, true, false, """ALTER {(:"B" => {"Count" :: INT32 NOT NULL})}""")]
    [InlineData(false, false, true, """DROP {(:"D" =>), ()-[:"R" =>]->()}""")]
    [InlineData(true, true, false, """SET {(:"A" =>), (:"B" => {"Count" :: INT32 NOT NULL}), (:"D" =>), (:"Local" =>), (:"T" =>), (:"Local")-[:"L" =>]->(:"B"), (:"B")-[:"R" =>]->(:"D"), (:"T")-[:"U" =>]->(:"T")}""")]
    [InlineData(true, false, true, """SET {(:"A" =>), (:"B" =>), (:"Local" =>), (:"T" =>), (:"Local")-[:"L" =>]->(:"B"), (:"T")-[:"U" =>]->(:"T")}""")]
    [InlineData(false, true, true, """SET {(:"B" => {"Count" :: INT32 NOT NULL}), (:"Local" =>), (:"T" =>), (:"Local")-[:"L" =>]->(:"B"), (:"T")-[:"U" =>]->(:"T")}""")]
    [InlineData(true, true, true, """SET {(:"A" =>), (:"B" => {"Count" :: INT32 NOT NULL}), (:"Local" =>), (:"T" =>), (:"Local")-[:"L" =>]->(:"B"), (:"T")-[:"U" =>]->(:"T")}""")]
    public void Compare_ElementChanges_ShouldTakeOverAfterChangingContent(bool add, bool alter, bool drop, string? change)
    {
        // Arrange
        var current = new GraphSchemaState
        {
            Type = new GqlGraphTypeCommand
            {
                IsClosed = true,
                Nodes = [new("B", [], []), new("D", [], []), new("Local", [], []), new("T", [], [])],
                Edges = [new("R", "B", "D", []), new("L", "Local", "B", []), new("U", "T", "T", [])]
            },
            Owned = { ("NODE TYPE", "B"), ("NODE TYPE", "D"), ("EDGE TYPE", "R") }
        };
        var schema = GraphSchema.Create("items", graph =>
        {
            if (add) { graph.Node("A", _ => { }); }
            graph.Node("B", node => { if (alter) { node.Property("Count").Int32Type().NotNull(); } });
            if (!drop)
            {
                graph.Node("D", _ => { });
                graph.Edge("R", "B", "D");
            }
            graph.Node("T", _ => { });
            graph.Edge("U", "T", "T");
        });
        string[] expected = change is null ? [] : ["ALTER CURRENT GRAPH TYPE " + change];
        const string takeover = """ALTER CURRENT GRAPH TYPE ALTER {(:"T" =>), (:"T")-[:"U" =>]->(:"T")}""";

        // Act
        var withTakeover = GraphSchemaComparison.Compare(schema, current);
        current.Owned.Add(("NODE TYPE", "T"));
        current.Owned.Add(("EDGE TYPE", "U"));
        var alreadyOwned = GraphSchemaComparison.Compare(schema, current);

        // Assert
        withTakeover.ShouldBe(expected.Append(takeover).ToArray());
        alreadyOwned.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Compare: Should take over a local edge when its endpoint changes")]
    public void Compare_ChangedEdge_ShouldAlterItsContent()
    {
        // Arrange
        var schema = GraphSchema.Create("items", graph =>
        {
            graph.Node("A", _ => { });
            graph.Node("B", _ => { });
            graph.Edge("R", "A", "B");
        });
        var current = new GraphSchemaState
        {
            Type = schema.Statements[0].GraphType! with { Edges = [new("R", "B", "A", [])] },
            Owned = { ("NODE TYPE", "A"), ("NODE TYPE", "B") }
        };

        // Act
        var changes = GraphSchemaComparison.Compare(schema, current);

        // Assert
        changes.ShouldHaveSingleItem().ShouldBe("""ALTER CURRENT GRAPH TYPE ALTER {(:"A")-[:"R" =>]->(:"B")}""");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Compare: Should match edge endpoints by their stored labels")]
    public async Task Compare_EndpointForms_ShouldCompareStoredLabels()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-forms", new());
        var database = await engine.CreateDatabaseAsync("items", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(t:T =>), (t)-[:U =>]->(:T IMPLIES), ()-[:ANY =>]->()}",
            cancellationToken: CancellationToken.None);
        var state = await GraphSchemaState.ReadAsync(session, CancellationToken.None);
        state.Owned.Add(("NODE TYPE", "T"));
        state.Owned.Add(("EDGE TYPE", "U"));
        var same = GraphSchema.Create("items", graph =>
        {
            graph.Node("T", _ => { });
            graph.Edge("U", "T", "T");
        });
        var narrowed = GraphSchema.Create("items", graph =>
        {
            graph.Node("T", _ => { });
            graph.Edge("U", "T", "T");
            graph.Edge("ANY", "T", "T");
        });

        // Act
        var unchanged = GraphSchemaComparison.Compare(same, state);
        var changed = GraphSchemaComparison.Compare(narrowed, state);

        // Assert
        state.Type.Edges.Select(edge => (edge.Type, edge.Source, edge.Target)).ShouldBe([("ANY", "", ""), ("U", "T", "T")]);
        unchanged.ShouldBeEmpty();
        changed.ShouldHaveSingleItem().ShouldBe("""ALTER CURRENT GRAPH TYPE ALTER {(:"T")-[:"ANY" =>]->(:"T")}""");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Compare: Should drop obsolete or conflicting indexes before creating in order")]
    public void Compare_Indexes_ShouldRespectNameKindTargetAndOwnership()
    {
        // Arrange
        var schema = GraphSchema.Create("items", graph => graph.Node("A", node =>
        {
            node.Property("Body").StringType();
            node.Property("Title").StringType();
            node.Property("Place").PointType();
            node.Property("Vector").VectorType();
            node.Index("A_Body_Text").Text("Body");
            node.Index("A_Title").Exact("Title");
            node.Index("A_Place_Point").Point("Place");
            node.Index("A_Vector_Vector").Vector("Vector", 3);
            node.Index("A_Body_Title_FullText").FullText("Body", "Title");
        }));
        var text = schema.Statements[1];
        var exact = schema.Statements[2];
        var point = schema.Statements[3];
        var vector = schema.Statements[4];
        var full = schema.Statements[5];
        var state = new GraphSchemaState
        {
            Type = schema.Statements[0].GraphType!,
            Owned = { ("NODE TYPE", "A"), ("INDEX", "obsolete"), ("INDEX", point.Name!), ("INDEX", vector.Name!) },
            Indexes =
            [
                exact with { Name = "obsolete", Property = "Old" },
                exact with { Name = "blocking" },
                text with { Name = "blockingText" },
                exact with { Name = "differentLabel", Definition = "B" },
                exact with { Name = "differentKind", Property = "Body" },
                text with { Name = "differentProperty", Property = "Title" },
                point with { Name = "myPoint" },
                point,
                vector with { Name = "myVector" },
                vector,
                full with { Name = "myFull" },
                full
            ]
        };

        // Act
        var changes = GraphSchemaComparison.Compare(schema, state);

        // Assert
        changes.ShouldBe(new[]
        {
            "DROP INDEX \"obsolete\"", "DROP INDEX \"blocking\"", "DROP INDEX \"blockingText\"",
            "DROP INDEX \"A_Body_Title_FullText\"",
            """CREATE TEXT INDEX "A_Body_Text" FOR ("n":"A") ON ("n"."Body")""",
            """CREATE INDEX "A_Title" FOR ("n":"A") ON ("n"."Title")""",
            """CREATE FULLTEXT INDEX "A_Body_Title_FullText" FOR ("n":"A") ON EACH ["n"."Body", "n"."Title"] OPTIONS {analyzer: 'simple'}"""
        });
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Compare: Should replace only the index whose options changed")]
    [InlineData("english", 2, GraphVectorSimilarity.Cosine, "A_Title_FullText", """CREATE FULLTEXT INDEX "A_Title_FullText" FOR ("n":"A") ON EACH ["n"."Title"] OPTIONS {analyzer: 'english'}""")]
    [InlineData("simple", 4, GraphVectorSimilarity.Cosine, "A_Vector_Vector", """CREATE VECTOR INDEX "A_Vector_Vector" FOR ("n":"A") ON ("n"."Vector") OPTIONS {dimension: 4, similarity: 'cosine'}""")]
    [InlineData("simple", 2, GraphVectorSimilarity.Euclidean, "A_Vector_Vector", """CREATE VECTOR INDEX "A_Vector_Vector" FOR ("n":"A") ON ("n"."Vector") OPTIONS {dimension: 2, similarity: 'euclidean'}""")]
    public void Compare_ChangedOptions_ShouldRecreateTheIndex(string analyzer, int dimension, GraphVectorSimilarity similarity,
        string index, string create)
    {
        // Arrange
        static GraphSchema Declare(string analyzer, int dimension, GraphVectorSimilarity similarity)
            => GraphSchema.Create("items", graph => graph.Node("A", node =>
            {
                node.Property("Title").StringType();
                node.Property("Vector").VectorType();
                node.Index("A_Title_FullText").FullText(analyzer, ["Title"]);
                node.Index("A_Vector_Vector").Vector("Vector", dimension, similarity);
            }));
        var old = Declare("simple", 2, GraphVectorSimilarity.Cosine);
        var state = new GraphSchemaState
        {
            Type = old.Statements[0].GraphType!,
            Indexes = old.Statements.Skip(1).ToArray(),
            Owned = { ("NODE TYPE", "A"), ("INDEX", "A_Title_FullText"), ("INDEX", "A_Vector_Vector") }
        };

        // Act
        var changes = GraphSchemaComparison.Compare(Declare(analyzer, dimension, similarity), state);

        // Assert
        changes.ShouldBe(new[] { $"DROP INDEX \"{index}\"", create });
    }
}
