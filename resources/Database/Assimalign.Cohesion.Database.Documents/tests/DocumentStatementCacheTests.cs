using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Tests;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// The statements that the sessions of a database share, so that a repeated text is parsed once.
/// </summary>
public sealed class DocumentStatementCacheTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should parse one shape once and bind every value (#1538)")]
    public async Task ExecuteAsync_RepeatedText_ShouldParseOnceAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string query = "SELECT i.n AS n, $other AS other FROM items AS i WHERE i.n = $value";
        await fixture.RowsAsync(query, Values(("value", 0), ("other", "x")));
        var kept = fixture.Database.Statements.Find(query).ShouldNotBeNull();
        var selects = kept.Selects.ShouldNotBeNull();

        // Act
        for (int i = 0; i < 1000; i++)
        {
            string other = "o" + i.ToString(CultureInfo.InvariantCulture);
            var rows = await fixture.RowsAsync(query, Values(("value", i % 50), ("other", other)));
            rows.ShouldBe([(i % 50).ToString(CultureInfo.InvariantCulture) + " " + other]);
        }

        // Assert: a text that is parsed again leaves a new entry.
        fixture.Database.Statements.Find(query).ShouldBeSameAs(kept);
        kept.Selects.ShouldBeSameAs(selects);
        selects.Count.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Statement cache: Should plan a repeated statement as a new one (#1538)")]
    [InlineData("SELECT RAW i.n FROM items AS i WHERE i.n >= $a ORDER BY i.n LIMIT $b OFFSET $c")]
    [InlineData("SELECT RAW i.n FROM items AS i ORDER BY i.n DESC LIMIT $b")]
    [InlineData("SELECT RAW i.n FROM items AS i WHERE i.n < $a ORDER BY i.n OFFSET $c")]
    [InlineData("SELECT i.g AS g, COUNT(*) AS c, SUM(i.n + $a) AS s FROM items AS i GROUP BY i.g HAVING COUNT(*) > $b ORDER BY i.g LIMIT $b")]
    [InlineData("SELECT DISTINCT i.g FROM items AS i WHERE i.n > $a ORDER BY i.g OFFSET $c")]
    [InlineData("SELECT RAW i.n FROM items AS i WHERE i.n IN (SELECT RAW j.n FROM items AS j WHERE j.n < $a ORDER BY j.n LIMIT $b) ORDER BY i.n")]
    [InlineData("SELECT RAW i.n FROM items AS i WHERE EXISTS (SELECT 1 FROM items AS j WHERE j.n = i.n + $a) ORDER BY i.n LIMIT $b")]
    [InlineData("SELECT RAW x FROM items AS i UNNEST i.a AS x WHERE i.n < $a ORDER BY x LIMIT $b")]
    [InlineData("SELECT RAW d.n FROM (SELECT i.n FROM items AS i WHERE i.n > $a ORDER BY i.n LIMIT $b) AS d OFFSET $c")]
    [InlineData("SELECT i.n AS n, j.g AS g FROM items AS i JOIN items AS j ON META(j).id = i.next WHERE i.n < $a ORDER BY i.n LIMIT $b")]
    [InlineData("SELECT i.n AS n, ROW_NUMBER() OVER (PARTITION BY i.g ORDER BY i.n DESC) AS r FROM items AS i WHERE i.n < $a ORDER BY i.n LIMIT $b")]
    [InlineData("SELECT i.n AS n FROM items AS i WHERE i.n < $b UNION ALL SELECT i.n AS n FROM items AS i WHERE i.n > $a ORDER BY n LIMIT $b")]
    [InlineData("SELECT RAW s.INDEX_NAME FROM COHESION_SCHEMA.INDEXES AS s ORDER BY s.INDEX_NAME LIMIT $b")]
    [InlineData("SELECT g, SUM(i.n) AS s FROM items AS i GROUP BY i.g AS g GROUP AS members ORDER BY g LIMIT $b")]
    public async Task ExecuteAsync_RepeatedShape_ShouldReturnTheSameRowsAsync(string query)
    {
        // Arrange
        await using var repeated = await CreateAsync();
        await repeated.ExecuteAsync("CREATE INDEX by_g ON items (g)");
        var random = new Random(7);
        bool returned = false;

        // Act / Assert
        for (int i = 0; i < 40; i++)
        {
            var values = Values(("a", random.Next(0, 50)), ("b", random.Next(0, 6)), ("c", random.Next(0, 6)));
            var rows = await repeated.RowsAsync(query, values);
            repeated.Database.Statements.Find(query).ShouldNotBeNull();
            // A caller's own tree takes no part in the cache.
            var alone = await repeated.RowsAsync(DocumentQueryRequest.FromOql(query, values));
            rows.ShouldBe(alone);
            returned |= rows.Count > 0;
        }
        returned.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Statement cache: Should check LIMIT and OFFSET at every execution (#1538)")]
    [InlineData("SELECT RAW i.n FROM items AS i ORDER BY i.n LIMIT $count")]
    [InlineData("SELECT RAW i.n FROM items AS i ORDER BY i.n LIMIT 5 OFFSET $count")]
    [InlineData("SELECT RAW (SELECT RAW j.n FROM items AS j ORDER BY j.n LIMIT $count) FROM items AS i LIMIT 1")]
    public async Task ExecuteAsync_BadCount_ShouldRefuseAsync(string query)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(query, Values(("count", 3)));

        // Act
        var negative = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query, Values(("count", -1))));
        var text = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query, Values(("count", "x"))));
        var missing = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query));
        var again = await fixture.RowsAsync(query, Values(("count", 3)));

        // Assert
        negative.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD00007");
        text.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD00007");
        missing.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD01005");
        again.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should see every change of the catalog (#1538)")]
    public async Task ExecuteAsync_CatalogChanges_ShouldBindAgainAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string query = "SELECT RAW i.n FROM items AS i WHERE i.n = $value";
        const string update = "UPDATE items AS i SET i.seen = TRUE WHERE i.n = $value RETURNING RAW i.n";
        var value = Values(("value", 7));
        (await ReadsAsync(query)).ShouldBe((50L, 0L));

        // Act / Assert: an index comes, changes its keys and goes.
        await other.ExecuteAsync("CREATE INDEX by_n ON items (n)", cancellationToken: CancellationToken.None);
        (await ReadsAsync(query)).Documents.ShouldBe(1);
        (await ReadsAsync(update)).Documents.ShouldBe(1);
        await other.ExecuteAsync("DROP INDEX by_n ON items", cancellationToken: CancellationToken.None);
        (await ReadsAsync(query)).Documents.ShouldBe(50);
        (await ReadsAsync(update)).Documents.ShouldBe(50);
        await other.ExecuteAsync("CREATE INDEX by_n ON items (g, n)", cancellationToken: CancellationToken.None);
        (await ReadsAsync(query)).Documents.ShouldBe(50);

        // The collection goes and another one takes its name.
        await other.ExecuteAsync("DROP COLLECTION items", cancellationToken: CancellationToken.None);
        var error = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query, value));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD01002");
        await other.ExecuteAsync("CREATE COLLECTION items", cancellationToken: CancellationToken.None);
        (await fixture.RowsAsync(query, value)).ShouldBeEmpty();
        await other.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('new', {'n': 7})", cancellationToken: CancellationToken.None);
        (await fixture.RowsAsync(query, value)).ShouldBe(["7"]);
        fixture.Database.Statements.Find(query).ShouldNotBeNull();

        async Task<(long Documents, long Entries)> ReadsAsync(string statement)
        {
            (await fixture.RowsAsync(statement, value)).ShouldBe(["7"]);
            return (fixture.Session.LastQueryDocumentsRead, fixture.Session.LastQueryIndexEntriesRead);
        }
    }

    // The documents that the first values read without the index, with it, and after it is gone.
    [Theory(DisplayName = "Cohesion Test [Documents] - Statement cache: Should choose what to read for the values and the indexes of each execution (#1538)")]
    [InlineData("SELECT RAW i.n FROM items AS i WHERE i.n = $a", 50, 1)]
    [InlineData("SELECT RAW i.n FROM items AS i WHERE i.n IN $list ORDER BY i.n LIMIT $b", 50, 3)]
    [InlineData("SELECT RAW META(i).id FROM items AS i WHERE i.n >= $a AND i.n < $c", 50, 3)]
    [InlineData("SELECT RAW COUNT(*) FROM items AS i WHERE i.n < $a", 50, 7)]
    [InlineData("SELECT RAW COUNT(*) FROM items AS i WHERE META(i).id != $id", 0, 0)]
    [InlineData("SELECT META(i).id AS id, $a AS a FROM items AS i WHERE META(i).id >= $id ORDER BY META(i).id DESC LIMIT $b OFFSET $a", 0, 0)]
    [InlineData("SELECT RAW [META(i).id, $a][$b - 1] FROM items AS i WHERE META(i).id = $id", 0, 0)]
    [InlineData("SELECT RAW [META(i).id, i.n][$b - 1] FROM items AS i WHERE META(i).id = $id", 1, 1)]
    [InlineData("SELECT RAW META(i).id FROM items AS i WHERE META(i).id IN (SELECT RAW j.next FROM items AS j WHERE j.n = $a)", 50, 1)]
    [InlineData("SELECT i.n AS n, (SELECT RAW COUNT(*) FROM items AS j WHERE META(j).id < $id) AS c FROM items AS i WHERE i.n = $a", 50, 1)]
    public async Task ExecuteAsync_ValuesAndIndexesChange_ShouldReadWhatEachNeedsAsync(string query, int scanned, int sought)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        Dictionary<string, object?>[] executions =
        [
            Values(("a", 7), ("b", 2), ("c", 10), ("id", "0007"), ("list", JsonSerializer.SerializeToElement(new[] { 4, 5, 6 }))),
            Values(("a", 0), ("b", 0), ("c", 50), ("id", ""), ("list", JsonSerializer.SerializeToElement(Array.Empty<int>()))),
            Values(("a", 49), ("b", 60), ("c", 3), ("id", "0049"), ("list", JsonSerializer.SerializeToElement(new object?[] { 1, null, "x" }))),
        ];
        await fixture.RowsAsync(query, executions[1]);
        var kept = fixture.Database.Statements.Find(query).ShouldNotBeNull();
        var selects = kept.Selects.ShouldNotBeNull();

        // Act / Assert
        await RunAsync(scanned);
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        await RunAsync(sought);
        await fixture.ExecuteAsync("DROP INDEX by_n ON items");
        await RunAsync(scanned);
        fixture.Database.Statements.Find(query).ShouldBeSameAs(kept);
        kept.Selects.ShouldBeSameAs(selects);

        async Task RunAsync(long expected)
        {
            for (int i = 0; i < executions.Length; i++)
            {
                var rows = await fixture.RowsAsync(query, executions[i]);
                var read = (fixture.Session.LastQueryDocumentsRead, fixture.Session.LastQueryIndexEntriesRead);
                if (i == 0) { read.LastQueryDocumentsRead.ShouldBe(expected); }
                // A caller's own tree takes no part in the cache.
                rows.ShouldBe(await fixture.RowsAsync(DocumentQueryRequest.FromOql(query, executions[i])));
                read.ShouldBe((fixture.Session.LastQueryDocumentsRead, fixture.Session.LastQueryIndexEntriesRead));
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should keep the plans of every select, once all of them succeed (#1538)")]
    public async Task ExecuteAsync_FailedPlanning_ShouldKeepNoPlansAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string query = "SELECT RAW i.n FROM items AS i WHERE i.n IN (SELECT RAW l.n FROM late AS l) ORDER BY i.n";

        // Act
        await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query));
        var kept = fixture.Database.Statements.Find(query).ShouldNotBeNull();
        var before = kept.Selects;
        await fixture.ExecuteAsync("CREATE COLLECTION late");
        await fixture.ExecuteAsync("INSERT INTO late (KEY, VALUE) VALUES ('1', {'n': 4})");
        var rows = await fixture.RowsAsync(query);

        // Assert
        before.ShouldBeNull();
        rows.ShouldBe(["4"]);
        fixture.Database.Statements.Find(query).ShouldBeSameAs(kept);
        kept.Selects.ShouldNotBeNull().Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should bind each transaction to its own snapshot (#1538)")]
    public async Task ExecuteAsync_OlderSnapshot_ShouldKeepItsCollectionAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string query = "SELECT RAW COUNT(*) FROM late AS i WHERE i.n >= $value";
        var value = Values(("value", 0));
        await using var transaction = await fixture.Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        (await fixture.RowsAsync("SELECT RAW COUNT(*) FROM items AS i")).ShouldBe(["50"]);

        // Act
        await other.ExecuteAsync("CREATE COLLECTION late", cancellationToken: CancellationToken.None);
        await other.ExecuteAsync("INSERT INTO late (KEY, VALUE) VALUES ('1', {'n': 1})", cancellationToken: CancellationToken.None);
        var newer = await fixture.RowsAsync(query, value, other);
        var error = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query, value));
        await transaction.RollbackAsync(CancellationToken.None);
        var after = await fixture.RowsAsync(query, value);

        // Assert
        newer.ShouldBe(["1"]);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD01002");
        after.ShouldBe(["1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should keep every kind of statement and run it again (#1538)")]
    public async Task ExecuteAsync_RepeatedWrites_ShouldRunEachTimeAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        string[] texts =
        [
            "BEGIN",
            "INSERT INTO items (KEY, VALUE) VALUES ($id, {'n': $n})",
            "UPSERT INTO items (KEY, VALUE) VALUES ($id, {'n': $n, 'up': TRUE})",
            "MERGE INTO items AS t USING [{'k': $id, 'n': $n}] AS s ON KEY s.k WHEN MATCHED THEN UPDATE SET n = s.n * 2",
            "UPDATE items AS i SET i.m = i.n + (SELECT RAW COUNT(*) FROM items AS j WHERE j.up)[0] WHERE META(i).id = $id",
            "CREATE COLLECTION IF NOT EXISTS extra",
            "COMMIT",
        ];
        var totals = new List<string>();

        // Act
        for (int i = 0; i < 5; i++)
        {
            var values = Values(("id", "w" + i.ToString(CultureInfo.InvariantCulture)), ("n", i));
            foreach (string text in texts.Where(text => !text.StartsWith("CREATE", StringComparison.Ordinal)))
            { await fixture.ExecuteAsync(text, text.Contains('$', StringComparison.Ordinal) ? values : null); }
            await fixture.ExecuteAsync(texts[5]);
            totals.Add(string.Join(",", await fixture.RowsAsync("SELECT RAW i.m FROM items AS i WHERE i.up ORDER BY i.m")));
        }
        long deleted = await fixture.ExecuteAsync("DELETE FROM items AS i WHERE i.up AND i.n > $n", Values(("n", 4)));
        long deletedAgain = await fixture.ExecuteAsync("DELETE FROM items AS i WHERE i.up AND i.n > $n", Values(("n", 0)));

        // Assert
        totals.ShouldBe(["1", "1,4", "1,4,7", "1,4,7,10", "1,4,7,10,13"]);
        foreach (string text in texts) { fixture.Database.Statements.Find(text).ShouldNotBeNull(text); }
        deleted.ShouldBe(2);
        deletedAgain.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should keep no refused, no overlong and no caller-owned text (#1538)")]
    public async Task ExecuteAsync_OtherTexts_ShouldNotBeKeptAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        int limit = DatabaseStatementCache<DocumentStatement>.TextLimit;
        const string query = "SELECT RAW COUNT(*) FROM items AS i";
        fixture.Database.Statements.Count.ShouldBe(0);

        // Act
        var first = await Should.ThrowAsync<DatabaseParseException>(() => fixture.RowsAsync("SELECT RAW FROM items"));
        var second = await Should.ThrowAsync<DatabaseParseException>(() => fixture.RowsAsync("SELECT RAW FROM items"));
        await Should.ThrowAsync<ArgumentException>(() => fixture.RowsAsync("  "));
        var overlong = await fixture.RowsAsync(query.PadRight(limit + 1));
        var request = DocumentQueryRequest.FromOql(query);
        var typed = await fixture.RowsAsync(request);
        int before = fixture.Database.Statements.Count;
        var longest = await fixture.RowsAsync(query.PadRight(limit));

        // Assert
        second.Message.ShouldBe(first.Message);
        second.Diagnostics.ShouldHaveSingleItem().Start.ShouldBe(first.Diagnostics[0].Start);
        overlong.ShouldBe(["50"]);
        typed.ShouldBe(["50"]);
        longest.ShouldBe(["50"]);
        before.ShouldBe(0);
        fixture.Database.Statements.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should stay within its limits (#1538)")]
    public async Task ExecuteAsync_ManyTexts_ShouldHoldTheLimitsAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var statements = fixture.Database.Statements;
        const string repeated = "SELECT RAW i.n FROM items AS i WHERE META(i).id = '0003'";
        await fixture.RowsAsync(repeated);
        var kept = statements.Find(repeated);
        string padding = string.Join(", ", Enumerable.Range(0, 1500));
        long heaviest = 0;

        // Act / Assert
        for (int i = 0; i < 600; i++)
        {
            string number = i.ToString(CultureInfo.InvariantCulture);
            string text = i % 4 == 0 ? "SELECT RAW " + number + " FROM [1] AS x WHERE " + number + " IN [" + padding + "]"
                : "SELECT RAW " + number + " FROM [1] AS x";
            (await fixture.RowsAsync(text)).ShouldBe([number]);
            statements.Count.ShouldBeLessThanOrEqualTo(DatabaseStatementCache<DocumentStatement>.EntryLimit);
            statements.Weight.ShouldBeLessThanOrEqualTo(DatabaseStatementCache<DocumentStatement>.WeightLimit);
            heaviest = Math.Max(heaviest, statements.Weight);
            (await fixture.RowsAsync(repeated)).ShouldBe(["3"]);
        }
        statements.Find(repeated).ShouldBeSameAs(kept);
        heaviest.ShouldBeGreaterThan(DatabaseStatementCache<DocumentStatement>.WeightLimit / 2);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should weigh the text and the tree (#1538)")]
    public void Parse_LongText_ShouldWeighTextAndTree()
    {
        // Arrange
        const int length = 10_000;
        const string statement = "SELECT RAW '' FROM [1] AS x";

        // Act
        int bare = DocumentStatement.Parse(statement, null).Weight;
        int blanks = DocumentStatement.Parse(statement + new string(' ', length), null).Weight;
        int literal = DocumentStatement.Parse(statement.Replace("''", "'" + new string('a', length) + "'", StringComparison.Ordinal), null).Weight;

        // Assert: blanks are in the text only, and the value of a literal is in the tree too.
        (blanks - bare).ShouldBeGreaterThanOrEqualTo(sizeof(char) * length);
        (literal - blanks).ShouldBeGreaterThanOrEqualTo(sizeof(char) * length);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should serve many sessions at the same time (#1538)")]
    public async Task ExecuteAsync_ManySessions_ShouldShareStatementsAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        string[] texts =
        [
            "SELECT RAW i.n FROM items AS i WHERE i.n = $value",
            "SELECT i.g AS g, COUNT(*) AS c, SUM(i.n) AS s FROM items AS i WHERE i.n < $value GROUP BY i.g ORDER BY i.g LIMIT $value",
            "SELECT RAW i.n FROM items AS i WHERE EXISTS (SELECT 1 FROM items AS j WHERE j.n = i.n + $value) ORDER BY i.n DESC LIMIT $value",
        ];
        var expected = new Dictionary<(string, int), List<string>>();
        foreach (string text in texts)
        {
            for (int value = 0; value < 8; value++)
            { expected[(text, value)] = await fixture.RowsAsync(DocumentQueryRequest.FromOql(text, Values(("value", value)))); }
        }
        fixture.Database.Statements.Count.ShouldBe(0);

        // Act
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            await using var session = await fixture.Database.CreateSessionAsync(CancellationToken.None);
            for (int i = 0; i < 90; i++)
            {
                string text = texts[(i + worker) % texts.Length];
                int value = (i * 5 + worker) % 8;
                (await fixture.RowsAsync(text, Values(("value", value)), session)).ShouldBe(expected[(text, value)]);
            }
        })));

        // Assert
        fixture.Database.Statements.Count.ShouldBe(3);
        foreach (string text in texts) { fixture.Database.Statements.Find(text)!.Selects.ShouldNotBeNull(); }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should explain what a repeated statement does now (#1538)")]
    public async Task ExecuteAsync_RepeatedExplain_ShouldFollowTheCatalogAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string query = "SELECT RAW i.n FROM items AS i WHERE i.n = $value LIMIT $count";
        var values = Values(("value", 3), ("count", 1));

        // Act
        var scan = await fixture.ExplainAsync(query, values);
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        var seek = await fixture.ExplainAsync(query, values);

        // Assert
        scan.ShouldNotContain(node => node.Index == "by_n");
        seek.ShouldContain(node => node.Index == "by_n");
        fixture.Database.Statements.Find("EXPLAIN " + query).ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Statement cache: Should serve the server from the same statements, a database at a time (#1538)")]
    public async Task ExecuteAsync_OverTheWire_ShouldShareTheDatabaseStatementsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var readers = new InMemoryConnectionListener();
        await using var engine = await DocumentDatabaseEngine.CreateBuilder("wire")
            .AddDatabase("documents", database => database
                .AddPrincipal("app", DatabaseRole.Reader, principal => principal.FromExternal("tests", "reader")))
            .AddDatabase("others")
            .AddServer(options => options.Listener = listener)
            .AddServer(options =>
            {
                options.Listener = readers;
                options.Authenticator = new ReaderAuthenticator();
            }).BuildAsync(token);
        foreach (var server in engine.Servers)
        {
            await server.StartAsync(token);
        }

        var database = await engine.OpenDatabaseAsync("documents", token);
        var others = await engine.OpenDatabaseAsync("others", token);
        await using var session = await database.CreateSessionAsync(token);
        await using var second = await others.CreateSessionAsync(token);
        const string text = "SELECT RAW i FROM [1, 2, 3, 4] AS i WHERE i > $low ORDER BY i LIMIT $count";
        DocumentStatement? kept = null;
        object? selects = null;

        // Act / Assert: an embedded session and the server run one statement.
        await TestWire.ConnectAsync(listener, "documents", async channel =>
        {
            (await ExecuteAsync(channel, text, """{"low":0,"count":2}""")).ShouldBe(["1", "2"]);
            kept = database.Statements.Find(text).ShouldNotBeNull();
            selects = kept.Selects.ShouldNotBeNull();
            (await ExecuteAsync(channel, text, """{"low":2,"count":5}""")).ShouldBe(["3", "4"]);
            (await ExecuteAsync(channel, "SELECT RAW", "{}")).ShouldBeNull();
        }, token);
        await using ((DatabaseResultSet)await session.ExecuteAsync(text, Values(("low", 0), ("count", 1)), token)) { }
        database.Statements.Find(text).ShouldBeSameAs(kept);
        kept!.Selects.ShouldBeSameAs(selects);
        database.Statements.Count.ShouldBe(1);
        others.Statements.Count.ShouldBe(0);
        await using ((DatabaseResultSet)await second.ExecuteAsync(text, Values(("low", 0), ("count", 1)), token)) { }
        others.Statements.Find(text).ShouldNotBeSameAs(kept);

        // A statement that one caller left is refused to a caller without the role.
        await TestWire.ConnectAsync(readers, "documents", async channel =>
            (await ExecuteAsync(channel, text, """{"low":0,"count":2}""", "CK07106")).ShouldBeNull(), token);

        // Returns null when the server refuses the statement.
        async Task<List<string>?> ExecuteAsync(ProtocolChannel channel, string statement, string values, string? code = null)
        {
            await TestWire.SendAsync(channel, (ProtocolMessageType)DocumentProtocolMessageType.Execute,
                new DocumentProtocolExecuteMessage(statement, Encoding.UTF8.GetBytes(values)).Encode(), token);
            List<string>? rows = [];
            while ((await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull() is { Type: not ProtocolMessageType.Ready } frame)
            {
                switch ((DocumentProtocolMessageType)frame.Type)
                {
                    case DocumentProtocolMessageType.Document: rows!.Add(Encoding.UTF8.GetString(frame.Payload.Span)); break;
                    case DocumentProtocolMessageType.Failure:
                        rows = null;
                        if (code is not null) { DocumentProtocolFailureMessage.Decode(frame.Payload.Span).Diagnostics[0].Code.ShouldBe(code); }
                        break;
                }
            }
            return rows;
        }
    }

    private static Dictionary<string, object?> Values(params (string Name, object? Value)[] values)
        => values.ToDictionary(pair => pair.Name, pair => pair.Value);

    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(50, i => JsonSerializer.Serialize(new
        {
            n = i,
            g = "g" + (i % 5).ToString(CultureInfo.InvariantCulture),
            a = new[] { i, -i },
            next = ((i + 1) % 50).ToString("D4", CultureInfo.InvariantCulture),
        }));
        return fixture;
    }

    // Every caller is the one that the database knows as a reader.
    private sealed class ReaderAuthenticator : DatabaseAuthenticator
    {
        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal,
            ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
            => ValueTask.FromResult<ClaimsPrincipal?>(new(new ClaimsIdentity([new Claim("sub", "reader", null, "tests")], "Test")));
    }
}
