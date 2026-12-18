using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Ide.Database.Internal;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Exercises the three query languages through the IDE protocol and live TCP sessions.
/// </summary>
public sealed class QueryTests
{
    /// <summary>
    /// Checks the editor caret convention across statement boundaries.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Split: A caret should execute the full script")]
    public void Split_EmptySelection_ShouldMatchOmittedSelection()
    {
        // Arrange
        var request = new QueryRequest("sql", "SELECT 1; SELECT 2;", "db");

        // Act
        var statements = ScriptSplitter.Split(request with { SelectionStart = 12, SelectionEnd = 12 });

        // Assert
        statements.Count.ShouldBe(2);
        statements.ShouldBe(ScriptSplitter.Split(request));
    }

    /// <summary>
    /// Checks typed SQL rows, transaction state and both catalog folders.
    /// </summary>
    /// <returns>The end-to-end SQL check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Execute: SQL should preserve transactions and browse tables and views")]
    public async Task Execute_SqlScript_ShouldReturnRowsCountsAndCatalogActionsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-sql");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        string endpoint = await program.StartAsync(engine, token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Sql", $"cohesion-db://{endpoint}", token);
        var document = await ide.NewQueryAsync(database, "sql", token);
        string values = string.Join(", ", Enumerable.Range(1, 101).Select(i => $"({i}, 'user;{i}')"));
        string script = $"""
            CREATE TABLE users (id BIGINT PRIMARY KEY, name TEXT);
            INSERT INTO users (id, name) VALUES {values};
            CREATE VIEW active_users AS SELECT id, name FROM users WHERE id < 3;
            BEGIN;
            /* nested /* ; */ ; DELETE FROM users; */
            UPDATE users SET name = 'changed' WHERE id = 1 RETURNING id, name;
            """;

        // Act
        var results = await ide.ExecuteAsync(new("sql", script, document.TargetNodeId), token);
        var rollback = await ide.ExecuteAsync(new("sql",
            "ROLLBACK; SELECT id, name FROM users WHERE id <-- ;\r 3 ORDER BY id; SELECT COUNT(*) FROM users;",
            database.Id), token);
        var schema = (await ide.ChildrenAsync(database, token)).Single(node => node.Label == "dbo");
        schema.Label.ShouldBe("dbo");
        var folders = await ide.ChildrenAsync(schema, token);
        var tables = await ide.ChildrenAsync(folders.Single(node => node.Label == "Tables"), token);
        var views = await ide.ChildrenAsync(folders.Single(node => node.Label == "Views"), token);
        var table = await ide.OpenAsync(tables.Single(node => node.Label == "users"), "Select first 100 rows", token);
        var view = await ide.OpenAsync(views.Single(node => node.Label == "active_users"), "Select first 100 rows", token);
        await ide.WaitForChangesAsync(2, token);

        // Assert
        results.ModelIcon.ShouldBe("model.sql");
        var nulls = await ide.ExecuteAsync(new("sql", "SELECT CAST(NULL AS TEXT), 'NULL'", database.Id), token);
        nulls.Views.OfType<TableView>().Single().NullCells.ShouldNotBeNull().ShouldBe([0]);
        var catalog = new TreeChanged("cohesion.database", database.Id);
        ide.Changes.ShouldBe([catalog, catalog]);
        var statuses = results.Views.OfType<MessagesView>().Single().Items;
        statuses.ShouldNotContain(message => message.Severity == ToolMessageSeverity.Error);
        statuses.Count(message => message.ElapsedMs != null).ShouldBe(5);
        statuses.ShouldContain(message => message.AffectedCount == 101);
        statuses.ShouldContain(message => message.AffectedCount == 1);
        results.Views.OfType<TableView>().Single().Rows.ShouldHaveSingleItem().ShouldBe(["1", "changed"]);
        var restored = rollback.Views.OfType<TableView>().ToArray();
        restored.Length.ShouldBe(2);
        restored[0].Columns[0].TypeName.ShouldBe("Int64");
        restored[0].Rows[0].ShouldBe(["1", "user;1"]);
        restored[1].Rows.Single().Single().ShouldBe("101");
        table.Views.OfType<TableView>().Single().TotalRowCount.ShouldBe(100);
        view.Views.OfType<TableView>().Single().TotalRowCount.ShouldBe(2);
    }

    /// <summary>
    /// Checks schema ordering, empty schemas and qualified previews for identically named objects.
    /// </summary>
    /// <returns>The SQL catalog check over the RPC loop.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Catalog: Should group tables and views by user schema and include empty schemas")]
    public async Task GetChildren_MultipleSchemas_ShouldIsolateObjectsAndHideSystemSchemasAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-schemas");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Sql", await program.StartAsync(engine, token), token);
        const string script = """
            CREATE SCHEMA sales;
            CREATE SCHEMA empty_space;
            CREATE TABLE dbo.orders (id INT);
            CREATE TABLE sales.orders (id INT);
            INSERT INTO dbo.orders VALUES (1);
            INSERT INTO sales.orders VALUES (2);
            CREATE VIEW dbo.active_orders AS SELECT id FROM dbo.orders;
            CREATE VIEW sales.active_orders AS SELECT id FROM sales.orders;
            """;
        var results = await ide.ExecuteAsync(new("sql", script, database.Id), token);
        results.Views.OfType<MessagesView>().Single().Items.ShouldNotContain(item => item.Severity == ToolMessageSeverity.Error);

        // Act
        var children = await ide.ChildrenAsync(database, token);
        var schemas = children.SkipLast(1);

        // Assert
        children.Last().Label.ShouldBe("System");
        schemas.Select(node => node.Label).ShouldBe(["dbo", "empty_space", "sales"]);
        foreach (var schema in schemas)
        {
            schema.Id.Value.ShouldBe($"{database.Id}/schema/{schema.Label}");
            var folders = await ide.ChildrenAsync(schema, token);
            folders.Select(node => node.Label).ShouldBe(["Tables", "Views", "Sequences"]);
            var tables = await ide.ChildrenAsync(folders[0], token);
            var views = await ide.ChildrenAsync(folders[1], token);
            if (schema.Label == "empty_space")
            {
                tables.ShouldBeEmpty();
                views.ShouldBeEmpty();
                continue;
            }

            var table = tables.ShouldHaveSingleItem();
            var view = views.ShouldHaveSingleItem();
            table.Id.Value.ShouldBe($"{schema.Id}/tables/orders");
            view.Id.Value.ShouldBe($"{schema.Id}/views/active_orders");
            table.Description.ShouldBeNull();
            view.Description.ShouldBeNull();
            foreach (var item in new[] { table, view })
            {
                var preview = await ide.OpenAsync(item, "Select first 100 rows", token);
                preview.Views.OfType<TableView>().Single().Rows.Single().Single().ShouldBe(schema.Label == "dbo" ? "1" : "2");
            }
        }
    }

    /// <summary>
    /// Slashes delimit node segments, apostrophes delimit SQL strings and quotes delimit identifiers.
    /// </summary>
    /// <returns>The escaped catalog check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Catalog: Should escape schema and table names in ids and previews")]
    public async Task GetChildren_QuotedSchemaAndTable_ShouldKeepDistinctSegmentsAndPreviewRowsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-escaped");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Sql", await program.StartAsync(engine, token), token);
        const string script = """
            CREATE SCHEMA "team's/sales";
            CREATE TABLE "team's/sales"."orders/""2026" (id INT);
            INSERT INTO "team's/sales"."orders/""2026" VALUES (42);
            """;
        var results = await ide.ExecuteAsync(new("sql", script, database.Id), token);
        results.Views.OfType<MessagesView>().Single().Items.ShouldNotContain(item => item.Severity == ToolMessageSeverity.Error);

        // Act
        var schema = (await ide.ChildrenAsync(database, token)).Single(node => node.Label == "team's/sales");
        var tables = (await ide.ChildrenAsync(schema, token)).Single(node => node.Label == "Tables");
        var table = (await ide.ChildrenAsync(tables, token)).ShouldHaveSingleItem();
        var preview = await ide.OpenAsync(table, "Select first 100 rows", token);

        // Assert
        schema.Id.Value.ShouldBe($"{database.Id}/schema/team%27s%2Fsales");
        table.Label.ShouldBe("orders/\"2026");
        table.Id.Value.ShouldBe($"{schema.Id}/tables/orders%2F%222026");
        preview.Views.OfType<TableView>().Single().Rows.Single().Single().ShouldBe("42");
    }

    /// <summary>
    /// Includes a surrogate pair before a selected script and another in the invalid token.
    /// </summary>
    /// <returns>The end-to-end diagnostic check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Execute: Selection should preserve UTF-16 ranges and stop on a syntax error")]
    public async Task Execute_SelectedSql_ShouldReportDocumentOffsetsAndStopAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-selection");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Sql", await program.StartAsync(engine, token), token);
        const string before = "SELECT '📚';\r\n";
        const string selected = "  SELECT 42;\r\n  SELECT * FROM t 🙃; SELECT 99;";
        const string text = before + selected + " SELECT 0;";
        int start = text.IndexOf("SELECT 42", StringComparison.Ordinal);
        int bad = text.IndexOf("🙃", StringComparison.Ordinal);
        var request = new QueryRequest("sql", text, database.Id, before.Length, before.Length + selected.Length);

        // Act
        var panel = await ide.ExecuteAsync(request, token);
        var resumed = await ide.ExecuteAsync(request with { ContinueOnError = true }, token);

        // Assert
        panel.Views.OfType<TableView>().ShouldHaveSingleItem().Rows.Single().Single().ShouldBe("42");
        resumed.Views.OfType<TableView>().Select(table => table.Rows.Single().Single()).ShouldBe(["42", "99"]);
        var messages = panel.Views.OfType<MessagesView>().Single().Items;
        messages.ShouldContain(item => item.Range == new TextRange(start, start + "SELECT 42;".Length));
        messages.ShouldContain(item => item.Severity == ToolMessageSeverity.Error && item.Text.Contains("CS00003", StringComparison.Ordinal)
            && item.Range == new TextRange(bad, bad + 2));
    }

    /// <summary>
    /// Verifies OQL projection and whole-document rendering from a discovered collection.
    /// </summary>
    /// <returns>The end-to-end Documents check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Execute: OQL should project rows and open whole documents from the tree")]
    public async Task Execute_OqlScript_ShouldDiscoverCollectionAndRenderDocumentsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = DocumentDatabaseEngine.CreateBuilder("ide-documents");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        var store = await engine.OpenDatabaseAsync("smoke", token);
        await using (var session = await store.CreateSessionAsync(token))
        {
            var items = await session.CreateCollectionAsync("items", token);
            await items.PutAsync(session, "1", """{"name":"anvil","score":3}"""u8.ToArray(), null, token);
            await items.PutAsync(session, "2", """{"name":"chisel","score":5}"""u8.ToArray(), null, token);
        }

        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Documents", await program.StartAsync(engine, token), token);
        var document = await ide.NewQueryAsync(database, "oql", token);
        const string script = "SELECT name, score FROM items WHERE score <-- ;\r 5; SELECT COUNT(*) AS n FROM items;";

        // Act
        var results = await ide.ExecuteAsync(new("oql", script, document.TargetNodeId), token);
        var collection = (await ide.ChildrenAsync(database, token)).Single(node => node.Label == "items");
        var preview = await ide.OpenAsync(collection, "Select first 100 documents", token);

        // Assert
        var tables = results.Views.OfType<TableView>().ToArray();
        tables.Length.ShouldBe(2);
        tables[0].Rows.ShouldHaveSingleItem().ShouldBe(["anvil", "3"]);
        tables[1].Rows.Single().Single().ShouldBe("2");
        var documents = preview.Views.OfType<TableView>().ShouldHaveSingleItem().Rows;
        documents.Select(row => JsonElement.Parse(row.Single()).GetProperty("name").GetString())
            .Order(StringComparer.Ordinal).ShouldBe(["anvil", "chisel"]);
    }

    /// <summary>
    /// Pins Studio's graph path formatting and its refused-left-arrow continuation regression.
    /// </summary>
    /// <returns>The end-to-end Graph check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Execute: GQL should render paths and continue after a refused arrow")]
    public async Task Execute_GqlScript_ShouldReturnRowsPathsAndLaterStatementsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = GraphDatabaseEngine.CreateBuilder("ide-graph");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Graph", await program.StartAsync(engine, token), token);
        var document = await ide.NewQueryAsync(database, "gql", token);
        const string script = """
            INSERT (a:Smoke {name: 'WireA'})-[:LINKS {w: 5}]->(b:Smoke {name: 'WireB'});
            MATCH (a:Smoke)-[r:LINKS]->(b) RETURN a.name, b.name, r.w;
            MATCH p = (a:Smoke)-[r:LINKS]->(b) RETURN p;
            """;
        const string arrows = "  MATCH (a)<-->(b) RETURN a; RETURN 1;";

        // Act
        var results = await ide.ExecuteAsync(new("gql", script, document.TargetNodeId), token);
        var rejected = await ide.ExecuteAsync(new("gql", "CREATE (n:Person)", database.Id), token);
        var continuation = await ide.ExecuteAsync(new("gql", arrows, database.Id, ContinueOnError: true), token);

        // Assert
        var tables = results.Views.OfType<TableView>().ToArray();
        tables.Length.ShouldBe(2);
        tables[0].Rows.Single().ShouldBe(["WireA", "WireB", "5"]);
        string path = tables[1].Rows.Single().Last();
        path.ShouldContain("WireB", Case.Sensitive);
        path.ShouldContain("LINKS", Case.Sensitive);
        rejected.Views.OfType<MessagesView>().Single().Items[0].Text
            .ShouldBe("Statement 1 failed. CG00002: Use INSERT to add nodes and relationships.");
        var messages = continuation.Views.OfType<MessagesView>().Single().Items;
        messages.ShouldContain(item => item.Severity == ToolMessageSeverity.Error && item.Range != null && item.Range.Start == 2);
        messages.ShouldContain(item => item.Range == new TextRange(arrows.Length - "RETURN 1;".Length, arrows.Length));
        continuation.Views.OfType<TableView>().Single().Rows.Single().Single().ShouldBe("1");
    }
}
