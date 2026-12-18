using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Sql;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>Exercises editing against the same sessions used by the test shell.</summary>
public sealed class LanguageTests
{
    /// <summary>Tests incomplete expressions and invalidation without expanding the database tree.</summary>
    /// <returns>The SQL catalog check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Complete: Should resolve SQL sources and refresh after ALTER TABLE")]
    public async Task Complete_IncompleteSql_ShouldResolveAliasesAndRefreshAfterDdlAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-language");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Sql", await program.StartAsync(engine, token), token);
        const string setup = """
            CREATE SCHEMA sales;
            CREATE TABLE sales."Order Items" ("Unit Price" NUMERIC(8,2), "odd""name" TEXT);
            CREATE TABLE orders (id INTEGER NOT NULL, item VARCHAR(50));
            CREATE VIEW active AS SELECT id FROM orders;
            CREATE FUNCTION billable(p INT) RETURNS BOOLEAN IMMUTABLE STRICT RETURN p > 0;
            """;
        Success(await ide.ExecuteAsync(new("sql", setup, database.Id), token));

        // Act
        async Task<LanguageCompletion[]> CompleteAsync(string query)
        {
            var result = await CompleteAtMarkerAsync(ide, database, "sql", query, token);
            result.IsIncomplete.ShouldBeFalse();
            return [.. result.Items];
        }
        var from = await CompleteAsync("SELECT * FROM |");
        var sales = await CompleteAsync("SELECT * FROM sales.|");
        var alias = await CompleteAsync("SELECT o.| FROM orders AS o");
        var quoted = await CompleteAsync("SELECT x.| FROM sales.\"Order Items\" x");
        var projection = await CompleteAsync("SELECT | FROM dbo.orders");
        const string hoverText = "SELECT o.item FROM orders o";
        var document = new LanguageDocument("sql", hoverText, database.Id);
        var table = await ide.Tool.HoverAsync(document, hoverText.IndexOf("orders", StringComparison.Ordinal), token);
        const string queryText = """SELECT o."Item", mystery, billable(o.id) FROM "Orders" AS o JOIN active ON true""";
        var classified = await ide.Tool.ClassifyAsync(document with { Text = queryText }, token);
        var field = await ide.Tool.HoverAsync(document, hoverText.IndexOf("item", StringComparison.Ordinal), token);
        Success(await ide.ExecuteAsync(new("sql", "ALTER TABLE orders ADD COLUMN shipped BOOLEAN;", database.Id), token));
        var cleared = await ide.Tool.ClassifyAsync(document, token);
        var updated = await CompleteAsync("SELECT * FROM orders WHERE |");

        // Assert
        var names = classified.Select(t => (queryText.Substring(t.Start, t.Length), t.Kind)).ToArray();
        names.ShouldContain(("\"Orders\"", LanguageTokenKind.Type));
        names.ShouldContain(("active", LanguageTokenKind.Type));
        names.ShouldContain(("\"Item\"", LanguageTokenKind.Property));
        names.ShouldContain(("billable", LanguageTokenKind.Function));
        names.ShouldNotContain(t => t.Item1 == "mystery");
        cleared.ShouldNotContain(t => t.Kind == LanguageTokenKind.Type || t.Kind == LanguageTokenKind.Property);
        foreach (string label in new[] { "sales", "orders", "active" })
        {
            from.ShouldContain(item => item.Label == label);
        }
        sales.ShouldHaveSingleItem().InsertText.ShouldBe("\"Order Items\"");
        alias.Select(item => item.Label).ShouldBe(["id", "item"]);
        quoted.Select(item => item.InsertText).ShouldBe(["\"Unit Price\"", "\"odd\"\"name\""]);
        foreach (string label in new[] { "item", "SELECT", "COUNT", "billable" })
        {
            projection.ShouldContain(item => item.Label == label);
        }
        projection.ShouldNotContain(item => item.Label == "shipped");
        updated.ShouldContain(item => item.Label == "shipped");
        table.ShouldNotBeNull().Markdown.ShouldContain("id");
        table.Markdown.ShouldContain("varchar(50)");
        field.ShouldNotBeNull().Markdown.ShouldContain("varchar(50)");
        field.Range.ShouldBe(new TextRange(9, 13));
        (await ide.Tool.HoverAsync(document with { Text = "SELECT id FROM orders" }, 7, token))
            .ShouldNotBeNull().Markdown.ShouldContain("integer, not null");
        (await ide.Tool.HoverAsync(document, 1, token)).ShouldBeNull();
        (await ide.Tool.HoverAsync(document with { Text = "SELECT * FROM active" }, 15, token))
            .ShouldNotBeNull().Markdown.ShouldContain("id");
        foreach (string query in new[] { "UPDATE |", "INSERT INTO |", "SELECT * FROM active JOIN |" })
        {
            (await CompleteAsync(query)).ShouldContain(item => item.Label == "orders");
        }
        foreach (string clause in new[] { "WHERE", "GROUP BY", "ORDER BY", "HAVING", "ON" })
        {
            (await CompleteAsync($"SELECT * FROM orders {clause} |")).ShouldContain(item => item.Label == "item");
        }
        (await CompleteAsync("SELECT | FROM orders a JOIN active b ON a.id=b.id"))
            .ShouldNotContain(item => item.Kind == LanguageCompletionKind.Field);
        string many = string.Join(", ", Enumerable.Range(1, 32).Select(i => $"column_{i} INTEGER"));
        Success(await ide.ExecuteAsync(new("sql", $"CREATE TABLE wide ({many});", database.Id), token));
        var wide = await ide.Tool.HoverAsync(document with { Text = "SELECT * FROM wide" }, 15, token);
        wide.ShouldNotBeNull().Markdown.ShouldContain("column_30");
        wide.Markdown.ShouldNotContain("column_31");
        wide.Markdown.ShouldContain("and 2 more");
        (await CompleteAsync("SELECT orders.| FROM orders")).ShouldContain(item => item.Label == "item");
        (await CompleteAsync("SELECT * FROM active; SELECT a.| FROM orders a JOIN active b ON a.id=b.id"))
            .ShouldContain(item => item.Label == "item");
    }

    /// <summary>Quoted identifiers preserve their spelling but use case-insensitive catalog and alias lookup.</summary>
    /// <returns>The SQL identifier check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Complete: Should match mixed-case SQL names and aliases")]
    public async Task Complete_QuotedMixedCase_ShouldResolveColumnsAndHoverAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-sql-case");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Sql", await program.StartAsync(engine, token), token);
        Success(await ide.ExecuteAsync(new("sql", """
            CREATE TABLE orders ("Item" VARCHAR(50));
            CREATE SCHEMA "Sales";
            CREATE VIEW "Sales"."OpenOrders" AS SELECT "Item" FROM orders;
            """, database.Id), token));

        // Act
        var table = await CompleteAtMarkerAsync(ide, database, "sql", """SELECT "Orders".| FROM "Orders" """, token);
        var alias = await CompleteAtMarkerAsync(ide, database, "sql", """SELECT "Ob".| FROM "ORDERS" AS "oB" """, token);
        var views = await CompleteAtMarkerAsync(ide, database, "sql", """SELECT * FROM "sALES".|""", token);
        var view = await CompleteAtMarkerAsync(ide, database, "sql", """SELECT "openOrders".| FROM "sales"."OPENORDERS" """, token);
        const string query = """SELECT "OB"."iTEM" FROM "DbO"."OrDeRs" AS "oB" """;
        var document = new LanguageDocument("sql", query, database.Id);
        var qualifier = await ide.Tool.HoverAsync(document, query.IndexOf("OB", StringComparison.Ordinal), token);
        var column = await ide.Tool.HoverAsync(document, query.IndexOf("iTEM", StringComparison.Ordinal), token);
        var relation = await ide.Tool.HoverAsync(document, query.IndexOf("OrDeRs", StringComparison.Ordinal), token);

        // Assert
        table.Items.ShouldHaveSingleItem().InsertText.ShouldBe("\"Item\"");
        alias.Items.ShouldHaveSingleItem().Label.ShouldBe("Item");
        views.Items.ShouldHaveSingleItem().Label.ShouldBe("OpenOrders");
        view.Items.ShouldHaveSingleItem().Label.ShouldBe("Item");
        qualifier.ShouldNotBeNull().Markdown.ShouldContain("dbo.orders");
        column.ShouldNotBeNull().Markdown.ShouldContain("varchar(50)");
        relation.ShouldNotBeNull().Markdown.ShouldContain("dbo.orders");
        relation.Markdown.ShouldContain("Item");
    }

    /// <summary>Only a top-level FROM list comma starts another relation.</summary>
    /// <returns>The SQL comma context check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Complete: Should offer relations after a FROM list comma")]
    public async Task Complete_AfterComma_ShouldOfferRelationsOnlyInFromListsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-sql-comma");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Sql", await program.StartAsync(engine, token), token);
        Success(await ide.ExecuteAsync(new("sql", "CREATE TABLE orders (id INTEGER);", database.Id), token));

        // Act and assert
        foreach (string sql in new[] { "SELECT * FROM orders, |", "SELECT * FROM orders o, dbo.|" })
        {
            var result = await CompleteAtMarkerAsync(ide, database, "sql", sql, token);
            result.Items.ShouldContain(item => item.Kind == LanguageCompletionKind.Relation && item.Label == "orders");
        }
        foreach (string sql in new[] { "SELECT id, | FROM orders", "SELECT * FROM orders ORDER BY id, |",
            "SELECT * FROM orders JOIN other ON COALESCE(id, |) = 1" })
        {
            var result = await CompleteAtMarkerAsync(ide, database, "sql", sql, token);
            result.Items.ShouldNotContain(item => item.Kind == LanguageCompletionKind.Relation);
        }
    }

    /// <summary>Labels, types and properties are scoped to their pattern variables.</summary>
    /// <returns>The graph catalog check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Complete: Should resolve GQL definitions and property keys")]
    public async Task Complete_GraphPatterns_ShouldScopeKeysToTheDeclaredLabelAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = GraphDatabaseEngine.CreateBuilder("ide-graph-language");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var db = await ide.ConnectAsync("Graph", await program.StartAsync(engine, token), token);
        Success(await ide.ExecuteAsync(new("gql", """
            INSERT (:Person {name: 'Ada'})-[:MEMBER {since: 2024}]->(:Team {title: 'A'});
            """, db.Id), token));

        // Act
        var labels = await CompleteAtMarkerAsync(ide, db, "gql", "MATCH (:|", token);
        var insert = await CompleteAtMarkerAsync(ide, db, "gql", "INSERT (n:|", token);
        var create = await CompleteAtMarkerAsync(ide, db, "gql", "CREATE (n:|", token);
        var index = await CompleteAtMarkerAsync(ide, db, "gql", "CREATE INDEX ix FOR (n:|", token);
        var types = await CompleteAtMarkerAsync(ide, db, "gql", "MATCH ()-[:|", token);
        var keys = await CompleteAtMarkerAsync(ide, db, "gql", "MATCH (n:Person) RETURN n.|", token);
        var wrongCase = await CompleteAtMarkerAsync(ide, db, "gql", "MATCH (n:person) RETURN n.|", token);
        var all = await CompleteAtMarkerAsync(ide, db, "gql", "MATCH (n) RETURN n.|", token);
        var document = new LanguageDocument("gql", "MATCH (n:Person)-[:MEMBER]->() RETURN n", db.Id);

        // Assert
        const string match = "MATCH (n:Person)-[r:MEMBER]->() RETURN n.name, r.since, n.unknownKey";
        var colored = await ide.Tool.ClassifyAsync(document with { Text = match }, token);
        colored.Where(t => t.Kind == LanguageTokenKind.Type).Select(t => match.Substring(t.Start, t.Length))
            .ShouldBe(["Person", "MEMBER"]);
        colored.Where(t => t.Kind == LanguageTokenKind.Property).Select(t => match.Substring(t.Start, t.Length))
            .ShouldBe(["name", "since"]);
        labels.Items.ShouldContain(item => item.Label == "Person");
        insert.Items.ShouldContain(item => item.Label == "Person");
        create.Items.ShouldNotContain(item => item.Kind == LanguageCompletionKind.Type);
        create.Items.ShouldContain(item => item.Kind == LanguageCompletionKind.Keyword && item.Label == "CREATE");
        index.Items.ShouldContain(item => item.Label == "Person");
        types.Items.ShouldHaveSingleItem().Label.ShouldBe("MEMBER");
        keys.Items.ShouldHaveSingleItem().Label.ShouldBe("name");
        wrongCase.Items.ShouldNotContain(item => item.Kind == LanguageCompletionKind.Field);
        (await ide.Tool.HoverAsync(document with { Text = "CREATE (n:Person)" }, 10, token)).ShouldBeNull();
        (await ide.Tool.HoverAsync(document with { Text = "MATCH (n:person) RETURN n" }, 10, token)).ShouldBeNull();
        foreach (string label in new[] { "name", "title", "since" })
        {
            all.Items.ShouldContain(item => item.Label == label);
        }
        (await ide.Tool.HoverAsync(document, 10, token)).ShouldNotBeNull().Markdown.ShouldContain("name");
        (await ide.Tool.HoverAsync(document, 20, token)).ShouldNotBeNull().Markdown.ShouldContain("since");
    }

    /// <summary>OQL collection positions use the Documents wire catalog.</summary>
    /// <returns>The collection check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Complete: Should suggest OQL collections at sources and targets")]
    public async Task Complete_DocumentSource_ShouldOfferCollectionsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = DocumentDatabaseEngine.CreateBuilder("ide-oql-language");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var db = await ide.ConnectAsync("Documents", await program.StartAsync(engine, token), token);
        Success(await ide.ExecuteAsync(new("oql", "CREATE COLLECTION items;", db.Id), token));

        // Act and assert
        foreach (string query in new[] { "SELECT * FROM |", "INSERT INTO |", "UPDATE |", "DROP COLLECTION IF EXISTS |",
            "CREATE INDEX by_id ON |", "SELECT * FROM other JOIN |", "SELECT * FROM other NEST |" })
        {
            var result = await CompleteAtMarkerAsync(ide, db, "oql", query, token);
            result.Items.ShouldContain(item => item.Label == "items");
        }
    }

    /// <summary>Uses the sampled fields of the first FROM collection when completing OQL expressions.</summary>
    /// <returns>The Documents field completion check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Complete: Should offer sampled OQL field paths and honor scope")]
    public async Task Complete_DocumentExpressions_ShouldOfferFieldsForTheFirstSourceAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = DocumentDatabaseEngine.CreateBuilder("ide-oql-fields");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var db = await ide.ConnectAsync("Documents", await program.StartAsync(engine, token), token);
        Success(await ide.ExecuteAsync(new("oql", """
            CREATE COLLECTION orders;
            CREATE COLLECTION other;
            INSERT INTO orders (KEY, VALUE) VALUES ('a', {total: 20, 'select': true, '': 2,
              shipping: {city: 'Seattle', 'a.b': {'a"b': true}}, items: [{sku: 'M1'}]});
            INSERT INTO other (KEY, VALUE) VALUES ('a', {unrelated: true});
            """, db.Id), token));
        var orders = (await ide.ChildrenAsync(db, token)).Single(node => node.Label == "orders");
        var folder = (await ide.ChildrenAsync(orders, token)).Single(node => node.Label == "Fields");

        // Act and assert
        var top = await CompleteAtMarkerAsync(ide, db, "oql", "SELECT | FROM orders o", token);
        const string select = "SELECT o.total, o.shipping.city, o.unknownKey FROM orders AS o";
        var colored = await ide.Tool.ClassifyAsync(new("oql", select, db.Id), token);
        colored.Where(t => t.Kind == LanguageTokenKind.Property).Select(t => select.Substring(t.Start, t.Length))
            .ShouldBe(["total", "shipping", "city"]);
        colored.ShouldContain(new LanguageToken(select.IndexOf("orders", StringComparison.Ordinal), 6, LanguageTokenKind.Type));
        top.IsIncomplete.ShouldBeFalse();
        var topFields = top.Items.Where(item => item.Kind == LanguageCompletionKind.Field).ToArray();
        topFields.Select(item => item.Label).ShouldBe(["select", "['']", "items", "shipping", "total"]);
        topFields[0].InsertText.ShouldBe("\"select\"");
        topFields[1].InsertText.ShouldBe("o['']");
        topFields[4].Detail.ShouldBe("number");
        await using var external = await (await engine.OpenDatabaseAsync("smoke", token)).CreateSessionAsync(token);
        await external.ExecuteAsync("INSERT INTO orders (KEY, VALUE) VALUES ('outside', {externalOnly: true})", cancellationToken: token);
        (await ide.BranchAsync(folder, token)).Children.ShouldNotContain(node => node.Label == "externalOnly");
        foreach (string text in new[] { "SELECT * FROM orders WHERE |", "SELECT * FROM orders ORDER BY |",
            "SELECT total FROM orders GROUP BY |", "SELECT * FROM orders WHERE total IS NOT DISTINCT FROM |",
            "SELECT o.| FROM orders AS o", "SELECT o.t| FROM orders o JOIN other ON KEY o.id" })
        {
            var result = await CompleteAtMarkerAsync(ide, db, "oql", text, token);
            result.Items.ShouldContain(item => item.Kind == LanguageCompletionKind.Field && item.Label == "total");
            result.Items.ShouldNotContain(item => item.Kind == LanguageCompletionKind.Field && item.Label == "unrelated");
        }

        var nested = await CompleteAtMarkerAsync(ide, db, "oql", "SELECT shipping.| FROM orders", token);
        nested.Items.Select(item => item.Label).ShouldBe(["a.b", "city"]);
        nested.Items[0].InsertText.ShouldBe("\"a.b\"");
        var quoted = await CompleteAtMarkerAsync(ide, db, "oql", "SELECT * FROM orders o WHERE o.shipping['a.b'].|", token);
        quoted.Items.ShouldHaveSingleItem().InsertText.ShouldBe("\"a\"\"b\"");
        var array = await CompleteAtMarkerAsync(ide, db, "oql", "SELECT items.| FROM orders", token);
        array.Items.ShouldBeEmpty();
        var element = await CompleteAtMarkerAsync(ide, db, "oql", "SELECT o.items[0].| FROM orders o", token);
        element.Items.ShouldHaveSingleItem().Label.ShouldBe("sku");
        foreach (string text in new[] { "SELECT | FROM unknown", "SELECT | FROM Orders", "SELECT | FROM (SELECT * FROM orders) o" })
        {
            var result = await CompleteAtMarkerAsync(ide, db, "oql", text, token);
            result.IsIncomplete.ShouldBeFalse();
            result.Items.ShouldAllBe(item => item.Kind == LanguageCompletionKind.Keyword);
        }

        // Rolling back to the savepoint removes the uncommitted field from completion.
        Success(await ide.ExecuteAsync(new("oql", "BEGIN; SAVEPOINT before_write; INSERT INTO orders (KEY, VALUE) VALUES ('b', {temporary: true});", db.Id), token));
        (await CompleteAtMarkerAsync(ide, db, "oql", "SELECT | FROM orders", token)).Items.ShouldContain(item => item.Label == "temporary");
        Success(await ide.ExecuteAsync(new("oql", "ROLLBACK TO SAVEPOINT before_write;", db.Id), token));
        (await CompleteAtMarkerAsync(ide, db, "oql", "SELECT | FROM orders", token)).Items.ShouldNotContain(item => item.Label == "temporary");
        Success(await ide.ExecuteAsync(new("oql", "ROLLBACK;", db.Id), token));
    }

    /// <summary>An unbound document needs no server to analyze syntax or offer keywords.</summary>
    /// <returns>The local editing check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Analyze: Should report only syntax with whole document UTF-16 ranges")]
    public async Task Analyze_UnboundScript_ShouldMapTheSecondStatementAndOnlySuggestKeywordsAsync()
    {
        // Arrange
        await using var tool = new DatabaseTool();
        const string script = "SELECT '📚;';\r\n  SELECT * FROM; SELECT * FROM missing;";
        int position = script.IndexOf("FROM;", StringComparison.Ordinal) + 4;
        var sql = new LanguageDocument("sql", script, null);

        // Act
        var errors = await tool.AnalyzeAsync(sql, CancellationToken.None);

        // Assert
        errors.ShouldHaveSingleItem().Range.ShouldBe(new TextRange(position, position + 1));
        errors[0].Code.ShouldBe("CS00003");
        (await tool.HoverAsync(sql, script.Length - 3, CancellationToken.None)).ShouldBeNull();
        foreach (var (language, keyword) in new[] { ("sql", "SELECT"), ("gql", "MATCH"), ("oql", "SELECT") })
        {
            var result = await tool.CompleteAsync(new(language, "", null), 0, CancellationToken.None);
            result.Items.ShouldContain(item => item.Label == keyword);
            result.Items.ShouldAllBe(item => item.Kind == LanguageCompletionKind.Keyword);
            (await tool.AnalyzeAsync(new(language, "?", null), CancellationToken.None)).ShouldNotBeEmpty();
        }
        foreach (string query in new[] { "SELECT 'foo''", "-- FROM ", "/* x /* nested */", "SELECT 'open" })
        {
            (await tool.CompleteAsync(sql with { Text = query }, query.Length, CancellationToken.None)).Items.ShouldBeEmpty();
        }
    }

    /// <summary>A query waiting for the wire handshake holds the real serial session gate.</summary>
    /// <param name="model">The database model.</param>
    /// <param name="language">The query language.</param>
    /// <param name="completion">A statement with a caret marker.</param>
    /// <returns>The gate timeout check.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Complete: Should return incomplete keywords while Run Query holds the gate")]
    [InlineData("Sql", "sql", "SELECT * FROM |")]
    [InlineData("Documents", "oql", "SELECT * FROM COHESION_SCHEMA.|")]
    public async Task Complete_BusySession_ShouldReturnBeforeTwoSecondsAsync(string model, string language, string completion)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var ide = new DatabaseIde(token);
        var db = await ide.ConnectAsync(model, listener.LocalEndpoint.ToString()!, token);
        var query = ide.Tool.ExecuteAsync(new(language, "SELECT id FROM orders;", db.Id), token).AsTask();
        using var client = await listener.AcceptTcpClientAsync(token);

        // Act
        var classification = ide.Tool.ClassifyAsync(new(language, "SELECT id FROM orders", db.Id), token);
        classification.IsCompletedSuccessfully.ShouldBeTrue();
        (await classification).Select(t => t.Kind).ShouldBe([LanguageTokenKind.Keyword, LanguageTokenKind.Keyword]);
        var watch = Stopwatch.StartNew();
        var result = await CompleteAtMarkerAsync(ide, db, language, completion, token);
        watch.Stop();
        client.Close();
        await query;

        // Assert
        result.IsIncomplete.ShouldBeTrue();
        result.Items.ShouldContain(item => item.Label == "SELECT");
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// SQL completes system views and their columns on demand and clears their colors with the catalog.
    /// </summary>
    /// <returns>The SQL System language check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Language: Should complete qualified SQL system views and classify their columns")]
    public async Task Complete_SqlSystemViews_ShouldUseQualifiedNamesAndShareCachedColumnsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-sql-system-language");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Sql", await program.StartAsync(engine, token), token);
        const string query = "SELECT t.TABLE_NAME FROM INFORMATION_SCHEMA.TABLES AS t";
        var document = new LanguageDocument("sql", query, database.Id);

        // Act and assert
        (await ide.Tool.AnalyzeAsync(document with { Text = "SELECT * FROM INFORMATION_SCHEMA.TABLES" }, token)).ShouldBeEmpty();
        (await ide.Tool.ClassifyAsync(document, token)).ShouldNotContain(span => span.Kind == LanguageTokenKind.Type || span.Kind == LanguageTokenKind.Property);
        engine.Servers.Single().Sessions.ShouldBeEmpty();
        var iso = await CompleteAtMarkerAsync(ide, database, "sql", "SELECT * FROM INFORMATION_SCHEMA.|", token);
        var cohesion = await CompleteAtMarkerAsync(ide, database, "sql", "SELECT * FROM \"cohesion_schema\".|", token);
        iso.IsIncomplete.ShouldBeFalse();
        iso.Items.ShouldContain(item => item.Label == "TABLES" && item.Kind == LanguageCompletionKind.Relation);
        cohesion.Items.ShouldContain(item => item.Label == "FUNCTIONS" && item.Kind == LanguageCompletionKind.Relation);
        var alias = await CompleteAtMarkerAsync(ide, database, "sql", "SELECT t.| FROM information_schema.tables AS t", token);
        var name = await CompleteAtMarkerAsync(ide, database, "sql", "SELECT TABLES.| FROM INFORMATION_SCHEMA.TABLES", token);
        alias.Items.Select(item => item.Label).ShouldBe(["TABLE_CATALOG", "TABLE_SCHEMA", "TABLE_NAME", "TABLE_TYPE"]);
        name.Items.ShouldBe(alias.Items);

        // Loading the ordinary catalog after the column header must preserve the system cache.
        var bare = await CompleteAtMarkerAsync(ide, database, "sql", "SELECT * FROM |", token);
        bare.Items.Where(item => item.Kind == LanguageCompletionKind.Schema).Select(item => item.Label).ShouldBe(["dbo"]);
        bare.Items.ShouldNotContain(item => item.Kind == LanguageCompletionKind.Relation);
        var spans = await ide.Tool.ClassifyAsync(document, token);
        var names = spans.Select(span => (query.Substring(span.Start, span.Length), span.Kind));
        names.ShouldContain(("TABLES", LanguageTokenKind.Type));
        names.ShouldContain(("TABLE_NAME", LanguageTokenKind.Property));
        Success(await ide.ExecuteAsync(new("sql", "CREATE TABLE orders (id INTEGER);", database.Id), token));
        (await ide.Tool.ClassifyAsync(document, token)).ShouldNotContain(span => span.Kind == LanguageTokenKind.Type || span.Kind == LanguageTokenKind.Property);
        (await CompleteAtMarkerAsync(ide, database, "sql", "SELECT * FROM |", token)).Items
            .ShouldContain(item => item.Label == "orders");
    }

    /// <summary>
    /// OQL suggests and colors system collections only when their catalog is qualified.
    /// </summary>
    /// <returns>The OQL System language check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Language: Should complete and classify qualified OQL system collections")]
    public async Task Complete_OqlSystemCollections_ShouldKeepBareFromForUserCollectionsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = DocumentDatabaseEngine.CreateBuilder("ide-oql-system-language");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Documents", await program.StartAsync(engine, token), token);
        Success(await ide.ExecuteAsync(new("oql", "CREATE COLLECTION items;", database.Id), token));

        // Act
        var qualified = await CompleteAtMarkerAsync(ide, database, "oql", "SELECT * FROM coHESION_schema.f|", token);
        var bare = await CompleteAtMarkerAsync(ide, database, "oql", "SELECT * FROM |", token);
        const string query = """SELECT * FROM COHESION_SCHEMA.FIELDS; SELECT * FROM "cohesion_schema.collections";""";
        var spans = await ide.Tool.ClassifyAsync(new("oql", query, database.Id), token);

        // Assert
        qualified.IsIncomplete.ShouldBeFalse();
        qualified.Items.Select(item => item.Label).ShouldBe(["COLLECTIONS", "FIELDS", "INDEXES", "OBJECT_OWNERSHIP"]);
        bare.Items.ShouldHaveSingleItem().Label.ShouldBe("items");
        spans.Where(span => span.Kind == LanguageTokenKind.Type).Select(span => query.Substring(span.Start, span.Length))
            .ShouldBe(["FIELDS", "\"cohesion_schema.collections\""]);
    }

    private static ValueTask<LanguageCompletionList> CompleteAtMarkerAsync(DatabaseIde ide, ToolNode database,
        string language, string query, CancellationToken cancellationToken = default)
    {
        int offset = query.IndexOf('|');
        return ide.Tool.CompleteAsync(new(language, query.Remove(offset, 1), database.Id), offset, cancellationToken);
    }

    private static void Success(ToolPanel panel) => panel.Views.OfType<MessagesView>().Single().Items
        .ShouldNotContain(message => message.Severity == ToolMessageSeverity.Error);
}
