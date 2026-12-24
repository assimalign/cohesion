using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Ide.Database.Internal;
using SqlObjectName = Assimalign.Cohesion.Ide.Database.Internal.SqlObjectName;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Exercises System folders and their actions against running Database engines.
/// </summary>
public sealed class SystemCatalogTests
{
    /// <summary>
    /// The SQL tree keeps virtual views and native definitions under System.
    /// </summary>
    /// <returns>The SQL System tree check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - System: Should browse SQL virtual views and built-in definitions")]
    public async Task GetChildren_SqlSystem_ShouldDescribeAndPreviewCatalogAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-sql-system");
        builder.Options.RootPath = program.RootPath;
        builder.Types.Add(SqlType.CreateDomain("registered_domain", SqlType.Integer));
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Sql", await program.StartAsync(engine, token), token);
        ShouldSucceed(await ide.ExecuteAsync(new("sql", """
            CREATE TABLE orders (id INTEGER);
            CREATE VIEW active_orders AS SELECT id FROM orders;
            CREATE FUNCTION billable(p INT) RETURNS BOOLEAN IMMUTABLE STRICT RETURN p > 0;
            """, database.Id), token));

        // Act
        var children = await ide.ChildrenAsync(database, token);
        var system = children.Last();
        var folders = await ide.ChildrenAsync(system, token);
        var isoViews = await ide.ChildrenAsync(folders[0], token);
        var cohesionViews = await ide.ChildrenAsync(folders[1], token);
        var view = isoViews.Single(node => node.Label == "TABLES");
        var columnFolder = (await ide.ChildrenAsync(view, token)).ShouldHaveSingleItem();
        var columns = await ide.ChildrenAsync(columnFolder, token);
        var results = await ide.OpenAsync(view, "Select first 100 rows", token);

        // Assert
        children.Select(node => node.Label).ShouldBe(["dbo", "Functions", "System"]);
        system.Icon.ShouldBe("folder");
        system.HasChildren.ShouldBeTrue();
        folders.Select(node => node.Label).ShouldBe(["INFORMATION_SCHEMA", "COHESION_SCHEMA", "Built-in functions", "Built-in types"]);
        isoViews.Select(node => node.Label).ShouldBe(isoViews.Select(node => node.Label).Order(StringComparer.Ordinal));
        cohesionViews.Select(node => node.Label).ShouldBe(cohesionViews.Select(node => node.Label).Order(StringComparer.Ordinal));
        cohesionViews.ShouldContain(node => node.Label == "OBJECT_OWNERSHIP");
        view.Icon.ShouldBe("view");
        view.Properties.ShouldNotBeNull().ShouldContain(new ToolProperty("Schema", "INFORMATION_SCHEMA"));
        view.Actions.ShouldHaveSingleItem().Id.Value.ShouldBe("database.query.select");
        columnFolder.Label.ShouldBe("Columns");
        columns.Select(node => node.Label).ShouldBe(["TABLE_CATALOG", "TABLE_SCHEMA", "TABLE_NAME", "TABLE_TYPE"]);
        columns[0].Properties.ShouldNotBeNull().ShouldContain(new ToolProperty("Data type", "varchar"));
        columns[0].Properties.ShouldNotBeNull().ShouldContain(new ToolProperty("Nullable", "Unknown"));
        ShouldSucceed(results);
        results.Views.OfType<OpenDocumentView>().ShouldHaveSingleItem().ShouldBe(
            new("sql", database.Id, "SELECT * FROM \"INFORMATION_SCHEMA\".\"TABLES\" LIMIT 100;"));
        results.Views.OfType<TableView>().ShouldHaveSingleItem().Rows.ShouldContain(row => row[2] == "orders");

        var functions = await ide.ChildrenAsync(folders[2], token);
        functions.ShouldNotContain(node => node.Label == "billable");
        functions.Select(node => node.Id).Distinct().Count().ShouldBe(functions.Count);
        functions.Single(node => node.Label.Equals("UPPER", StringComparison.OrdinalIgnoreCase)).Properties.ShouldNotBeNull().ShouldBe(
            [new ToolProperty("Kind", "SCALAR"), new("Parameter types", "TEXT"), new("Return type", "TEXT"),
                new("Volatility", "IMMUTABLE"), new("Null behavior", "RETURNS NULL ON NULL INPUT")]);
        functions.Single(node => node.Label == "COALESCE").Properties.ShouldBe([new ToolProperty("Kind", "SPECIAL FORM")]);
        var types = await ide.ChildrenAsync(folders[3], token);
        types.Select(node => node.Label).ShouldBe(engine.Types.Where(type => !type.IsDomain).Select(type => type.Name).Order(StringComparer.Ordinal));
        var integer = types.Single(node => node.Label == "INTEGER");
        integer.Description.ShouldBe("INT, INT4");
        integer.Properties.ShouldNotBeNull().ShouldBe([new ToolProperty("Base type", "INTEGER"), new("Aliases", "INT, INT4")]);
        var date = types.Single(node => node.Label == "DATE");
        date.Description.ShouldBeNull();
        date.Properties.ShouldNotBeNull().ShouldBe([new ToolProperty("Base type", "DATE")]);
        var userFunctions = await ide.ChildrenAsync(children[1], token);
        userFunctions.ShouldHaveSingleItem().Label.ShouldBe("billable");
    }

    /// <summary>
    /// Compares the published System tree with the running engine's registered virtual views.
    /// </summary>
    /// <returns>The SQL inventory and wire compatibility check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - System: Should match the engine's complete SQL virtual view inventory")]
    public async Task GetChildren_SqlSystemInventory_ShouldMatchRegisteredViewsAndBindOverTcpAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-sql-system-inventory");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        string endpoint = await program.StartAsync(engine, token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Sql", endpoint, token);
        await using var session = new WireSession(WireSession.ParseLocalEndPoint($"cohesion-db://{endpoint}").ShouldNotBeNull(),
            DatabaseModel.Sql, "smoke");
        var client = await session.ConnectAsync<SqlConnection>(token);
        await client.ExecuteAsync("CREATE TABLE sample (id INTEGER);", cancellationToken: token);
        await client.ExecuteAsync("CREATE VIEW sample_view AS SELECT id FROM sample;", cancellationToken: token);

        // Act and assert. The three public catalogs omit the virtual relations even with populated user metadata.
        foreach (string catalog in new[] { "TABLES", "VIEWS", "COLUMNS" })
        {
            var rows = await client.QueryAsync($"""
                SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.{catalog}
                WHERE TABLE_SCHEMA IN ('INFORMATION_SCHEMA', 'COHESION_SCHEMA');
                """, cancellationToken: token);
            rows.ShouldBeEmpty();
        }

        var system = (await ide.ChildrenAsync(database, token)).Last();
        var folders = await ide.ChildrenAsync(system, token);
        var served = new List<string>();
        foreach (var schema in folders.Where(node => node.Context == "schema"))
        {
            foreach (var view in await ide.ChildrenAsync(schema, token))
            {
                var name = new SqlObjectName(schema.Label, view.Label);
                var rows = await client.QueryAsync($"SELECT * FROM {name.QuotedName} LIMIT 0;", cancellationToken: token);
                rows.Count.ShouldBe(0);
                rows.Columns.ShouldNotBeEmpty();
                served.Add($"{name.Schema}.{name.Name}");
            }
        }

        // Only the test can inspect this registry. The wire checks above also catch entries that fail to bind.
        var assembly = typeof(SqlDatabaseEngine).Assembly;
        const string registryType = "Assimalign.Cohesion.Database.Sql.Internal.SqlSystemViews";
        const string definitionType = "Assimalign.Cohesion.Database.Sql.Internal.SqlSystemViewDefinition";
        var relations = assembly.GetType(registryType)?.GetProperty("Relations", BindingFlags.Static | BindingFlags.NonPublic);
        var registered = (relations?.GetValue(null) as IEnumerable).ShouldNotBeNull(RegistryMoved(registryType, "Relations"));
        var definition = assembly.GetType(definitionType);
        var schemaProperty = (definition?.GetProperty("Schema")).ShouldNotBeNull(RegistryMoved(definitionType, "Schema"));
        var nameProperty = (definition?.GetProperty("Name")).ShouldNotBeNull(RegistryMoved(definitionType, "Name"));
        var names = registered.Cast<object>().Select(view => $"{schemaProperty.GetValue(view)}.{nameProperty.GetValue(view)}");
        served.Order(StringComparer.Ordinal).ShouldBe(names.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Documents exposes the four virtual collections and defers the field sample until Run Query.
    /// </summary>
    /// <returns>The Documents System tree and preview check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - System: Should preview Documents catalogs and defer filtered field sampling")]
    public async Task GetChildren_DocumentsSystem_ShouldDeferSamplingAndPreviewTheCatalogAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = DocumentDatabaseEngine.CreateBuilder("ide-documents-system");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Documents", await program.StartAsync(engine, token), token);
        ShouldSucceed(await ide.ExecuteAsync(new("oql", """
            CREATE COLLECTION "a'first";
            CREATE COLLECTION later;
            CREATE INDEX by_title ON "a'first" (title);
            INSERT INTO "a'first" (KEY, VALUE) VALUES ('a', {title:'First'});
            INSERT INTO later (KEY, VALUE) VALUES ('a', {other:true});
            """, database.Id), token));

        // Act
        var children = await ide.ChildrenAsync(database, token);
        var serverSession = engine.Servers.Single().Sessions.Single().DatabaseSession.ShouldBeOfType<DocumentDatabaseSession>();
        var readBefore = LastQueryDocumentsRead(serverSession);
        var collections = await ide.ChildrenAsync(children.Last(), token);
        var fields = collections.Single(node => node.Label == "COHESION_SCHEMA.FIELDS");
        (await ide.ChildrenAsync(fields, token)).ShouldBeEmpty();
        var editable = await ide.OpenAsync(fields, "Select first 100 documents", token);

        // Assert
        children.Select(node => node.Label).ShouldBe(["a'first", "later", "System"]);
        collections.Select(node => node.Label).ShouldBe(["COHESION_SCHEMA.COLLECTIONS", "COHESION_SCHEMA.FIELDS",
            "COHESION_SCHEMA.INDEXES", "COHESION_SCHEMA.OBJECT_OWNERSHIP"]);
        // This is the server's read count for the last query on the IDE's actual TCP session.
        readBefore.ShouldBe(0);
        LastQueryDocumentsRead(serverSession).ShouldBe(readBefore);
        collections.ShouldAllBe(node => !node.HasChildren && node.Properties != null && node.Properties.Count == 1);
        var document = editable.Views.ShouldHaveSingleItem().ShouldBeOfType<OpenDocumentView>();
        document.ShouldBe(new("oql", database.Id, "SELECT * FROM COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = 'a''first' LIMIT 100;"));

        var fieldRows = await ide.ExecuteAsync(new(document.Language, document.InitialText, document.TargetNodeId), token);
        ShouldSucceed(fieldRows);
        using var row = JsonDocument.Parse(fieldRows.Views.OfType<TableView>().ShouldHaveSingleItem().Rows.ShouldHaveSingleItem().Single());
        row.RootElement.GetProperty("FIELD_PATH").GetString().ShouldBe("title");
        row.RootElement.GetProperty("COLLECTION_NAME").GetString().ShouldBe("a'first");
        LastQueryDocumentsRead(serverSession).ShouldBe(1);

        foreach (var collection in collections.Where(node => node != fields))
        {
            collection.Actions.ShouldHaveSingleItem().Id.Value.ShouldBe("database.query.select");
            var results = await ide.OpenAsync(collection, "Select first 100 documents", token);
            ShouldSucceed(results);
            results.Views.OfType<TableView>().ShouldHaveSingleItem().Rows.ShouldNotBeEmpty();
        }
    }

    /// <summary>
    /// Graph opens and runs every catalog statement with the normal GQL result renderer.
    /// </summary>
    /// <returns>The Graph System tree and query check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - System: Should run all Graph SHOW statements including object ownership")]
    public async Task OpenPanel_GraphSystem_ShouldRunEveryShowStatementAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = GraphDatabaseEngine.CreateBuilder("ide-graph-system");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Graph", await program.StartAsync(engine, token), token);
        ShouldSucceed(await ide.ExecuteAsync(new("gql", """
            ALTER CURRENT GRAPH TYPE SET {} OPEN;
            INSERT (:Person {name: 'Ada'})-[:MEMBER]->(:Team);
            CREATE INDEX names FOR (n:Person) ON (n.name);
            """, database.Id), token));

        // Act and assert
        var system = (await ide.ChildrenAsync(database, token)).Last();
        system.Label.ShouldBe("System");
        var statements = await ide.ChildrenAsync(system, token);
        statements.Select(node => node.Label).ShouldBe(["Labels", "Relationship types", "Property keys", "Indexes", "Constraints",
            "Current graph type", "Object ownership"]);
        foreach (var node in statements)
        {
            node.HasChildren.ShouldBeFalse();
            string statement = "SHOW " + node.Label.ToUpperInvariant();
            node.Properties.ShouldBe([new ToolProperty("Statement", statement)]);
            var results = await ide.OpenAsync(node, "Run", token);
            ShouldSucceed(results);
            results.Views.OfType<OpenDocumentView>().ShouldHaveSingleItem().ShouldBe(new("gql", database.Id, statement));
            var table = results.Views.OfType<TableView>().ShouldHaveSingleItem();
            table.Columns.ShouldNotBeEmpty();
            if (node.Label == "Object ownership")
            {
                table.Columns.ShouldContain(column => column.Name == "OWNER");
                table.Rows.ShouldNotBeEmpty();
            }
        }
    }

    private static string RegistryMoved(string type, string member)
        => $"The SQL engine's internal system view registry moved. Expected {type}.{member}. "
            + $"Update the IDE inventory check for {nameof(SqlCatalogReader)}.{nameof(SqlCatalogReader.SystemViews)}.";

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_LastQueryDocumentsRead")]
    private static extern long LastQueryDocumentsRead(DocumentDatabaseSession session);

    private static void ShouldSucceed(ToolPanel panel)
        => panel.Views.OfType<MessagesView>().ShouldHaveSingleItem().Items
            .ShouldNotContain(message => message.Severity == ToolMessageSeverity.Error);
}
