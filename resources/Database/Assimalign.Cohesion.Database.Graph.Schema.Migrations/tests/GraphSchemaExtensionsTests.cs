using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Schema;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests.TestObjects;
using Assimalign.Cohesion.Database.Hosting;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests;

public sealed class GraphSchemaExtensionsTests
{
    private sealed record Person(string Name, string? Email);
    private sealed record Knows(int Since);

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - A database application applies a declaration at build")]
    public async Task Schema_Application_ShouldDeclarePeopleAndRelationships()
    {
        // Arrange
        using var files = new GraphFiles();
        string root = files.RootPath;
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddGraphEngine("social", graph =>
        {
            graph.Options.RootPath = root;
            graph.AddDatabase("people", database => database.Schema(schema =>
            {
                schema.Node<Person>("Person", node =>
                {
                    node.Required(person => person.Name);
                    node.Index(person => person.Email);
                });
                schema.Edge<Knows>("KNOWS", "Person", "Person", edge =>
                    edge.Property(knows => knows.Since));
            }));
        });

        // Act
        await using var app = builder.Build();
        var engine = app.Context.GetEngine<GraphDatabaseEngine>("social");
        var database = await engine.OpenDatabaseAsync("people");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:Person {Name:'Ada'})-[:KNOWS {Since:2020}]->(:Person {Name:'Eve'})");

        // Assert
        (await GraphFiles.RowsAsync(session, "SHOW INDEXES")).ShouldHaveSingleItem()[3].ShouldBe("Person_Email");
        (await GraphFiles.RowsAsync(session, "MATCH ()-[k:KNOWS]->() RETURN k.Since")).ShouldHaveSingleItem()[0].ShouldBe(2020);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - SQL and Graph declarations resolve side by side")]
    public void AddDatabase_BothNamespaces_ShouldResolveEachBuilder()
    {
        // Arrange
        var sql = SqlDatabaseEngine.CreateBuilder("sql");
        var graph = GraphDatabaseEngine.CreateBuilder("graph");
        var tables = SqlSchema.Create("a", _ => { });
        var nodes = GraphSchema.Create("a", _ => { });

        // Act
        var sqlResult = sql.AddDatabase(tables)
            .AddDatabase("b", db => db.Schema(_ => { }).ShouldBeSameAs(db))
            .AddDatabase("c", db => db.Schema(SqlSchema.Create("c", _ => { })).ShouldBeSameAs(db));
        var graphResult = graph.AddDatabase(nodes)
            .AddDatabase("b", db => db.Schema(_ => { }).ShouldBeSameAs(db))
            .AddDatabase("c", db => db.Schema(GraphSchema.Create("C", _ => { })).ShouldBeSameAs(db));

        // Assert
        sqlResult.ShouldBeSameAs(sql);
        graphResult.ShouldBeSameAs(graph);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Null receivers, declarations and actions are refused at the call")]
    public void Schema_NullArgument_ShouldNameIt()
    {
        // Arrange
        var engine = GraphDatabaseEngine.CreateBuilder("graph");
        var schema = GraphSchema.Create("a", _ => { });
        GraphDatabaseBuilder none = null!;
        GraphDatabaseEngineBuilder missing = null!;

        // Act
        var receiver = Should.Throw<ArgumentNullException>(() => missing.AddDatabase(schema));

        // Assert
        receiver.ParamName.ShouldBe("builder");
        Should.Throw<ArgumentNullException>(() => engine.AddDatabase((GraphSchema)null!)).ParamName.ShouldBe("schema");
        Should.Throw<ArgumentNullException>(() => none.Schema(schema)).ParamName.ShouldBe("builder");
        Should.Throw<ArgumentNullException>(() => none.Schema(_ => { })).ParamName.ShouldBe("builder");
        engine.AddDatabase("a", database =>
        {
            Should.Throw<ArgumentNullException>(() => database.Schema((Action<GraphSchemaBuilder>)null!)).ParamName.ShouldBe("declare");
            Should.Throw<ArgumentNullException>(() => database.Schema((GraphSchema)null!)).ParamName.ShouldBe("schema");
        });
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Invalid declarations leave the builder available for exactly one schema")]
    public void Schema_InvalidOrRepeated_ShouldRefuseRegistration()
    {
        // Arrange
        var engine = GraphDatabaseEngine.CreateBuilder("graph");
        var schema = GraphSchema.Create("people", _ => { });

        // Act
        engine.AddDatabase("people", database =>
        {
            var wrong = Should.Throw<ArgumentException>(() => database.Schema(GraphSchema.Create("other", _ => { })));
            wrong.ParamName.ShouldBe("schema");
            wrong.Message.ShouldStartWith("Schema 'other' cannot be declared for database 'people'.");
            Should.Throw<GraphSchemaException>(() => database.Schema(graph => graph.Edge("K", "A", "B")));
            database.Schema(schema);
            var duplicate = Should.Throw<InvalidOperationException>(() => database.Schema(_ => throw new Exception()));
            duplicate.Message.ShouldBe("Database 'people' already has a schema declaration.");
            Should.Throw<InvalidOperationException>(() => database.Schema(schema)).Message.ShouldBe(duplicate.Message);
        });

        // Assert
        Should.Throw<InvalidOperationException>(() => engine.AddDatabase(schema));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Build freezes all three registration paths")]
    public async Task Schema_AfterBuild_ShouldRefuseEveryChange()
    {
        // Arrange
        GraphDatabaseBuilder database = null!;
        var builder = GraphDatabaseEngine.CreateBuilder("graph").AddDatabase("a", db => database = db);
        var schema = GraphSchema.Create("a", _ => { });

        // Act
        await using var engine = await builder.BuildAsync();

        // Assert
        Should.Throw<InvalidOperationException>(() => database.Schema(schema));
        Should.Throw<InvalidOperationException>(() => database.Schema(_ => { }));
        Should.Throw<InvalidOperationException>(() => builder.AddDatabase(GraphSchema.Create("people", _ => { })));
    }
}
