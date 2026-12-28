using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Schema.Tests;

public sealed class GraphSchemaExecutionTests
{
    private static GraphSchema Articles() => GraphSchema.Create("articles", schema =>
    {
        schema.Node("Article", node =>
        {
            node.Property("Title").StringType().NotNull();
            node.Property("Body").StringType();
            node.Property("Location").PointType();
            node.Property("Embedding").VectorType();
            node.Index("Article_Title").Exact("Title");
            node.Index("Article_Body_Text").Text("Body");
            node.Index("Article_Title_Body_FullText").FullText("Title", "Body");
            node.Index("Article_Body_FullText").FullText("english", ["Body"]);
            node.Index("Article_Location_Point").Point("Location");
            node.Index("Article_Embedding_Vector").Vector("Embedding", 2);
        });
        schema.Edge("CITES", "Article", "Article", edge =>
        {
            edge.Property("Weight").Int32Type().NotNull();
            edge.Property("Note").StringType().NotNull();
            edge.Property("Source").StringType();
            edge.Property("Location").PointType();
            edge.Property("Embedding").VectorType();
            edge.Index("CITES_Note_FullText").FullText("Note");
            edge.Index("CITES_Source_Note_FullText").FullText("english", ["Source", "Note"]);
            edge.Index("CITES_Location_Point").Point("Location");
            edge.Index("CITES_Embedding_Vector").Vector("Embedding", 3, GraphVectorSimilarity.Euclidean);
        });
        schema.Edge("NEXT", "Article", "Article");
    });

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Create: Should render each node and edge index in declaration order")]
    public void Create_AllIndexMethods_ShouldRenderInDeclarationOrder()
    {
        // Arrange
        var schema = Articles();

        // Act
        var statements = schema.Statements.Select(command => command.ToString()).ToArray();

        // Assert
        statements.ShouldBe(new[]
        {
            """ALTER CURRENT GRAPH TYPE ADD {(:"Article" => {"Body" :: STRING, "Embedding" :: VECTOR, "Location" :: POINT, "Title" :: STRING NOT NULL}), (:"Article")-[:"CITES" => {"Embedding" :: VECTOR, "Location" :: POINT, "Note" :: STRING NOT NULL, "Source" :: STRING, "Weight" :: INT32 NOT NULL}]->(:"Article"), (:"Article")-[:"NEXT" =>]->(:"Article")}""",
            """CREATE INDEX "Article_Title" FOR ("n":"Article") ON ("n"."Title")""",
            """CREATE TEXT INDEX "Article_Body_Text" FOR ("n":"Article") ON ("n"."Body")""",
            """CREATE FULLTEXT INDEX "Article_Title_Body_FullText" FOR ("n":"Article") ON EACH ["n"."Title", "n"."Body"] OPTIONS {analyzer: 'simple'}""",
            """CREATE FULLTEXT INDEX "Article_Body_FullText" FOR ("n":"Article") ON EACH ["n"."Body"] OPTIONS {analyzer: 'english'}""",
            """CREATE POINT INDEX "Article_Location_Point" FOR ("n":"Article") ON ("n"."Location")""",
            """CREATE VECTOR INDEX "Article_Embedding_Vector" FOR ("n":"Article") ON ("n"."Embedding") OPTIONS {dimension: 2, similarity: 'cosine'}""",
            """CREATE FULLTEXT INDEX "CITES_Note_FullText" FOR ()-["r":"CITES"]-() ON EACH ["r"."Note"] OPTIONS {analyzer: 'simple'}""",
            """CREATE FULLTEXT INDEX "CITES_Source_Note_FullText" FOR ()-["r":"CITES"]-() ON EACH ["r"."Source", "r"."Note"] OPTIONS {analyzer: 'english'}""",
            """CREATE POINT INDEX "CITES_Location_Point" FOR ()-["r":"CITES"]-() ON ("r"."Location")""",
            """CREATE VECTOR INDEX "CITES_Embedding_Vector" FOR ()-["r":"CITES"]-() ON ("r"."Embedding") OPTIONS {dimension: 3, similarity: 'euclidean'}"""
        });
        GraphSchemaTests.AssertRoundTrip(schema);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Edge: Should reference the declared endpoint labels")]
    public async Task ExecuteAsync_EdgeEndpoints_ShouldReferenceDeclaredNodes()
    {
        // Arrange
        var schema = Articles();
        await using var engine = GraphDatabaseEngine.Create("endpoints", new());
        var database = await CreateArticlesAsync(engine, schema, CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE DROP {(:Article =>)}", cancellationToken: CancellationToken.None));

        // Assert
        schema.Statements[0].GraphType!.Edges.ShouldAllBe(edge =>
            edge.SourceKind == GqlGraphEndpointKind.Label && edge.TargetKind == GqlGraphEndpointKind.Label);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03011");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - ExecuteAsync: Should enforce the graph type and expose all indexes in memory")]
    public async Task ExecuteAsync_InMemory_ShouldEnforceTheDeclaration()
    {
        // Arrange
        var schema = Articles();
        await using var engine = GraphDatabaseEngine.Create("memory", new());

        // Act
        var database = await CreateArticlesAsync(engine, schema, CancellationToken.None);

        // Assert
        await AssertArticlesAsync(database, schema, CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - OpenDatabaseAsync: Should recover the graph type, indexes and data after restart")]
    public async Task OpenDatabaseAsync_Restart_ShouldRecoverTheDeclarationAndData()
    {
        // Arrange
        var schema = Articles();
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await using (var engine = GraphDatabaseEngine.Create("disk", new() { RootPath = root }))
            {
                await CreateArticlesAsync(engine, schema, CancellationToken.None);
            }

            // Act
            await using var restarted = GraphDatabaseEngine.Create("disk", new() { RootPath = root });
            var database = await restarted.OpenDatabaseAsync(schema.Name, CancellationToken.None);

            // Assert
            await AssertArticlesAsync(database, schema, CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<GraphDatabase> CreateArticlesAsync(
        GraphDatabaseEngine engine, GraphSchema schema, CancellationToken cancellationToken)
    {
        var database = await engine.CreateDatabaseAsync(schema.Name, cancellationToken);
        await using var session = await database.CreateSessionAsync(cancellationToken);
        foreach (var command in schema.Statements)
        {
            await session.ExecuteAsync(command.ToString(), cancellationToken: cancellationToken);
        }
        await session.ExecuteAsync("""
            INSERT (:Article {Title:'One', Body:'graphs', Location:point({x:4,y:3}), Embedding:vector([1,0])})
              -[:CITES {Note:'reference', Source:'book', Weight:2, Location:point({x:0,y:1}), Embedding:vector([1,0,0])}]->
              (:Article {Title:'Two'})
            """, cancellationToken: cancellationToken);
        return database;
    }

    private static async Task AssertArticlesAsync(GraphDatabase database, GraphSchema schema, CancellationToken cancellationToken)
    {
        await using var session = await database.CreateSessionAsync(cancellationToken);
        var current = schema.Statements[0].GraphType! with { Operation = GqlGraphTypeOperation.Set };
        var type = (await RowsAsync(session, "SHOW CURRENT GRAPH TYPE", cancellationToken)).Single();
        type.ShouldBe(new object?[] { schema.Name.ToString(), "OPEN", current.ToString() });

        var indexes = await RowsAsync(session, "SHOW INDEXES", cancellationToken);
        indexes.Count.ShouldBe(schema.Statements.Skip(1).Sum(command => command.FullText?.Properties.Count ?? 1));
        foreach (var command in schema.Statements.Skip(1))
        {
            var rows = indexes.Where(row => Equals(row[3], command.Name)).ToArray();
            var keys = command.FullText?.Properties ?? [command.Property!];
            rows.Select(row => row[4]).ShouldBe(keys);
            foreach (var row in rows)
            {
                row[0].ShouldBe(schema.Name.ToString());
                row[1].ShouldBeOfType<Guid>().ShouldNotBe(Guid.Empty);
                row[2].ShouldBe(command.FullText?.LabelsOrTypes.Single() ?? command.Definition);
                row[5..].ShouldBe(new object?[]
                {
                    false, command.Method!.Value.ToString().ToUpperInvariant(), command.Relationship ? "RELATIONSHIP" : "NODE",
                    command.FullText?.Analyzer, command.Dimension, command.Similarity
                });
            }
        }

        var badNode = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("INSERT (:Article {Body:'missing title'})", cancellationToken: cancellationToken));
        badNode.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        var badEdge = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("INSERT (:Article {Title:'A'})-[:CITES {Note:'bad', Weight:1.5}]->(:Article {Title:'B'})",
                cancellationToken: cancellationToken));
        badEdge.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        var data = await RowsAsync(session,
            "MATCH (a:Article)-[c:CITES]->(b:Article) RETURN a.Title,c.Note,c.Weight,b.Title", cancellationToken);
        data.Single().ShouldBe(new object?[] { "One", "reference", 2, "Two" });
    }

    private static async Task<List<object?[]>> RowsAsync(
        GraphDatabaseSession session, string command, CancellationToken cancellationToken)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(command, cancellationToken: cancellationToken);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(cancellationToken))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return rows;
    }
}
