using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed partial class GraphStatementCacheTests
{
    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should see every change of the catalog (#1538)")]
    public async Task ExecuteAsync_CatalogChanges_ShouldPlanAgainAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string query = "MATCH (p:Person) WHERE p.k = $value RETURN p.k";
        const string update = "MATCH (p:Person) WHERE p.k = $value SET p.g = p.g + 0";
        const string late = "MATCH (p:Late) WHERE p.k = $value RETURN p.k";
        var value = Values(("value", 7L));
        (await DecodedAsync(query)).ShouldBeGreaterThanOrEqualTo(50);

        // Act / Assert: an index comes, changes its property and goes.
        await ChangeAsync("CREATE INDEX by_k FOR (p:Person) ON (p.k)");
        (await DecodedAsync(query)).ShouldBe(1);
        (await DecodedAsync(update)).ShouldBeLessThan(5);
        await ChangeAsync("DROP INDEX by_k");
        (await DecodedAsync(query)).ShouldBeGreaterThanOrEqualTo(50);
        (await DecodedAsync(update)).ShouldBeGreaterThanOrEqualTo(50);
        await ChangeAsync("CREATE INDEX by_k FOR (p:Person) ON (p.g)");
        (await DecodedAsync(query)).ShouldBeGreaterThanOrEqualTo(50);

        // A label comes with the first node that has it, and goes.
        (await WarningsAsync(late)).ShouldBe(["CG01010"]);
        (await WarningsAsync(late)).ShouldBe(["CG01010"]);
        await ChangeAsync("INSERT (:Late {k: 7})");
        (await WarningsAsync(late)).ShouldBeEmpty();
        (await fixture.RowsAsync(late, value)).ShouldBe(["7"]);
        await ChangeAsync("MATCH (p:Late) DELETE p");
        await ChangeAsync("DROP LABEL Late");
        (await WarningsAsync(late)).ShouldBe(["CG01010"]);
        (await fixture.RowsAsync(late, value)).ShouldBeEmpty();
        fixture.Plans(late).ShouldHaveSingleItem();

        async Task ChangeAsync(string text) => await other.ExecuteAsync(text, cancellationToken: CancellationToken.None);

        async Task<long> DecodedAsync(string text)
        {
            await fixture.Session.ExecuteAsync(text, value, CancellationToken.None);
            var kept = fixture.Plan(text);
            long before = fixture.Database.Store.NodeRecordsDecoded;
            var result = await fixture.Session.ExecuteAsync(text, value, CancellationToken.None);
            if (result is DatabaseResultSet set) { await using (set) { await foreach (var row in set.GetRowsAsync(CancellationToken.None)) { row.GetValue(0).ShouldBe(7L); } } }
            fixture.Plan(text).ShouldBeSameAs(kept);
            return fixture.Database.Store.NodeRecordsDecoded - before;
        }

        async Task<string[]> WarningsAsync(string text)
        {
            await using var result = (DatabaseResultSet)await fixture.Session.ExecuteAsync(text, value, CancellationToken.None);
            return result.Diagnostics.Select(diagnostic => diagnostic.Code!).ToArray();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should follow the graph type (#1538)")]
    public async Task ExecuteAsync_GraphTypeChanges_ShouldPlanAgainAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string insert = "INSERT (:Item {k: $k})";
        const string query = "MATCH (i:Item) RETURN COUNT(*) AS n";
        await fixture.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:Item => {k :: INT64 NOT NULL})}");
        await fixture.ExecuteAsync(insert, Values(("k", 1L)));
        await fixture.RowsAsync(query);
        var writing = fixture.Plan(insert);
        var reading = fixture.Plan(query);

        // Act
        await Should.ThrowAsync<DatabaseException>(() => fixture.ExecuteAsync(insert, Values(("k", "a"))));
        await fixture.ExecuteAsync("ALTER CURRENT GRAPH TYPE DROP {(:Item =>)}");
        long loose = await fixture.ExecuteAsync(insert, Values(("k", "a")));
        long same = await fixture.ExecuteAsync(insert, Values(("k", 2L)));
        var rows = await fixture.RowsAsync(query);

        // Assert
        (loose, same).ShouldBe((1L, 1L));
        rows.ShouldBe(["3"]);
        fixture.Plans(insert).ShouldNotContain(writing);
        fixture.Plan(query).ShouldNotBeSameAs(reading);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should keep no plan of a planning that failed (#1538)")]
    public async Task ExecuteAsync_FailedPlanning_ShouldKeepNoPlanAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string query = "MATCH (p:Person) SEARCH p IN (FULLTEXT INDEX words FOR 'red' LIMIT 3) SCORE AS s RETURN p.k ORDER BY p.k";

        // Act
        var first = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query));
        var tree = fixture.Database.Statements.Find(query).ShouldNotBeNull();
        var plans = fixture.Plans(query);
        await fixture.ExecuteAsync("CREATE FULLTEXT INDEX words FOR (p:Person) ON EACH [p.t]");
        var rows = await fixture.RowsAsync(query);

        // Assert
        first.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG01026");
        plans.ShouldBeEmpty();
        rows.Count.ShouldBe(3);
        fixture.Plan(query).Syntax.ShouldBeSameAs(tree.Syntax);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should share no plan with an older snapshot (#1538)")]
    public async Task ExecuteAsync_OlderSnapshot_ShouldPlanForItselfAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string query = "MATCH (p:Late) RETURN COUNT(*) AS n";
        await using var transaction = await fixture.Session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var before = await fixture.RowsAsync(query);
        var older = fixture.Plan(query);

        // Act
        await other.ExecuteAsync("INSERT (:Late {k: 1})", cancellationToken: CancellationToken.None);
        var newer = await fixture.RowsAsync(query, session: other);
        var kept = fixture.Plan(query);
        var still = await fixture.RowsAsync(query);
        var unchanged = fixture.Plan(query);
        await transaction.RollbackAsync(CancellationToken.None);
        var after = await fixture.RowsAsync(query);

        // Assert
        before.ShouldBe(["0"]);
        newer.ShouldBe(["1"]);
        still.ShouldBe(["0"]);
        after.ShouldBe(["1"]);
        kept.ShouldNotBeSameAs(older);
        unchanged.ShouldBeSameAs(kept);
        fixture.Plan(query).ShouldBeSameAs(kept);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Statement cache: Should keep the changes of a transaction to itself (#1538)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_UncommittedCatalog_ShouldKeepNoPlanAsync(bool commits)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string query = "MATCH (p:Late) RETURN COUNT(*) AS n";
        await fixture.RowsAsync(query);
        await using var transaction = await fixture.Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        await fixture.ExecuteAsync("INSERT (:Late {k: 1})");

        // Act
        var own = await fixture.RowsAsync(query);
        var plans = fixture.Plans(query);
        var outside = await fixture.RowsAsync(query, session: other);
        if (commits) { await transaction.CommitAsync(CancellationToken.None); }
        else { await transaction.RollbackAsync(CancellationToken.None); }
        var after = await fixture.RowsAsync(query, session: other);
        var kept = fixture.Plan(query);
        var again = await fixture.RowsAsync(query);

        // Assert: the statement keeps a plan again as soon as the transaction ended either way.
        own.ShouldBe(["1"]);
        outside.ShouldBe(["0"]);
        string expected = commits ? "1" : "0";
        after.ShouldBe([expected]);
        again.ShouldBe([expected]);
        plans.ShouldHaveSingleItem().ShouldNotBeSameAs(kept);
        fixture.Plan(query).ShouldBeSameAs(kept);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should give a version to a snapshot that sees every change of the catalog (#1538)")]
    public async Task FindVersion_ChangesOfTheCatalog_ShouldFollowTheSnapshotAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        long? first = await VersionAsync(fixture.Session);
        await using var transaction = await fixture.Session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);

        // Act
        long? data = await VersionAsync(other, "INSERT (:Person {k: 1})");
        long? second = await VersionAsync(other, "INSERT (:Late {k: 1})");
        long? older = await VersionAsync(fixture.Session);
        await transaction.RollbackAsync(CancellationToken.None);
        long? third = await VersionAsync(fixture.Session);

        // Assert
        data.ShouldBe(first);
        second.ShouldNotBeNull().ShouldBeGreaterThan(first.ShouldNotBeNull());
        older.ShouldBeNull();
        third.ShouldBe(second);

        async Task<long?> VersionAsync(GraphDatabaseSession session, string? text = null)
        {
            if (text is not null) { await session.ExecuteAsync(text, cancellationToken: CancellationToken.None); }
            return await fixture.Database.RunAsync(session, operation => ValueTask.FromResult(fixture.Database.Catalog.FindVersion(operation.Context.Snapshot)), CancellationToken.None);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should run a repeated write each time (#1538)")]
    public async Task ExecuteAsync_RepeatedWrites_ShouldRunEachTimeAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        string[] texts =
        [
            "START TRANSACTION",
            "INSERT (:Doc {id: $id, n: $n})",
            "MATCH (d:Doc {id: $id}), (p:Person {k: $n}) INSERT (d)-[:ABOUT {n: $n}]->(p)",
            "MERGE (d:Doc {id: $id}) ON CREATE SET d.created = TRUE ON MATCH SET d.n = d.n * 2",
            "MATCH (d:Doc {id: $id}) SET d.m = d.n + 1, d:Seen",
            "COMMIT",
        ];
        const string query = "MATCH (d:Doc&Seen)-[a:ABOUT]->(p) RETURN d.m, p.k ORDER BY d.m";
        const string delete = "MATCH (d:Doc) WHERE d.m > $m DETACH DELETE d";
        var totals = new List<string>();

        // Act
        for (int i = 0; i < 5; i++)
        {
            var values = Values(("id", "w" + i.ToString(CultureInfo.InvariantCulture)), ("n", (long)i));
            foreach (string text in texts) { await fixture.ExecuteAsync(text, text.Contains('$', StringComparison.Ordinal) ? values : null); }
            totals.Add(string.Join(",", await fixture.RowsAsync(query)));
        }
        await fixture.ExecuteAsync(delete, Values(("m", 6L)));
        var some = await fixture.RowsAsync(query);
        await fixture.ExecuteAsync(delete, Values(("m", 0L)));
        var none = await fixture.RowsAsync(query);

        // Assert
        totals.ShouldBe(["1 0", "1 0,3 1", "1 0,3 1,5 2", "1 0,3 1,5 2,7 3", "1 0,3 1,5 2,7 3,9 4"]);
        some.ShouldBe(["1 0", "3 1", "5 2"]);
        none.ShouldBeEmpty();
        foreach (string text in texts) { fixture.Database.Statements.Find(text).ShouldNotBeNull(text); }
        foreach (string text in texts.Skip(1).Take(4)) { fixture.Plan(text); }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should keep no refused, no overlong and no caller-owned text (#1538)")]
    public async Task ExecuteAsync_OtherTexts_ShouldNotBeKeptAsync()
    {
        // Arrange
        await using var fixture = await Fixture.CreateAsync();
        int limit = DatabaseStatementCache<GraphStatement>.TextLimit;
        const string query = "MATCH (p) RETURN COUNT(*) AS n";

        // Act
        var first = await Should.ThrowAsync<DatabaseParseException>(() => fixture.RowsAsync("MATCH (p RETURN p"));
        var second = await Should.ThrowAsync<DatabaseParseException>(() => fixture.RowsAsync("MATCH (p RETURN p"));
        await Should.ThrowAsync<ArgumentException>(() => fixture.RowsAsync("  "));
        var overlong = await fixture.RowsAsync(query.PadRight(limit + 1));
        var typed = await fixture.RowsAsync(GraphQueryRequest.FromGql(query));
        int before = fixture.Database.Statements.Count;
        var longest = await fixture.RowsAsync(query.PadRight(limit));

        // Assert
        second.Message.ShouldBe(first.Message);
        second.Diagnostics[0].Location.ShouldBe(first.Diagnostics[0].Location);
        overlong.ShouldBe(["0"]);
        typed.ShouldBe(["0"]);
        longest.ShouldBe(["0"]);
        before.ShouldBe(0);
        fixture.Database.ReadStatement(query.PadRight(limit)).ShouldBeSameAs(fixture.Plan(query.PadRight(limit)));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should stay within its limits (#1538)")]
    public async Task ExecuteAsync_ManyTexts_ShouldHoldTheLimitsAsync()
    {
        // Arrange
        await using var fixture = await Fixture.CreateAsync();
        var statements = fixture.Database.Statements;
        const string repeated = "RETURN $value AS v";
        await fixture.RowsAsync(repeated, Values(("value", 1L)));
        await fixture.RowsAsync(repeated, Values(("value", "1")));
        var kept = fixture.Plans(repeated);
        string padding = string.Join(", ", Enumerable.Range(0, 1000));
        long heaviest = 0;

        // Act / Assert
        for (int i = 0; i < 400; i++)
        {
            string number = i.ToString(CultureInfo.InvariantCulture);
            string text = i % 4 == 0 ? "RETURN " + number + " AS v, " + number + " IN [" + padding + "] AS w" : "RETURN " + number + " AS v";
            (await fixture.RowsAsync(text)).ShouldBe([i % 4 == 0 ? number + " True" : number]);
            statements.Count.ShouldBeLessThanOrEqualTo(DatabaseStatementCache<GraphStatement>.EntryLimit);
            statements.Weight.ShouldBeLessThanOrEqualTo(DatabaseStatementCache<GraphStatement>.WeightLimit);
            heaviest = Math.Max(heaviest, statements.Weight);
            (await fixture.RowsAsync(repeated, Values(("value", (long)i)))).ShouldBe([number]);
            (await fixture.RowsAsync(repeated, Values(("value", number)))).ShouldBe([number]);
        }
        kept.Length.ShouldBe(2);
        fixture.Plans(repeated).ShouldBe(kept, ignoreOrder: true);
        heaviest.ShouldBeGreaterThan(DatabaseStatementCache<GraphStatement>.WeightLimit / 2);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should weigh the tree, the plan and the parameter names (#1538)")]
    public async Task ExecuteAsync_KeptPlan_ShouldWeighAllThatItKeepsAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const int length = 10_000;
        const string query = "MATCH (p:Person {k: $a})-[r:KNOWS]->(q:Person) RETURN q.k, r.since";

        // Act
        int tree = fixture.Database.ReadStatement(query).Weight;
        await fixture.RowsAsync(query, Values(("a", 1L)));
        var entry = fixture.Plan(query);
        int plan = entry.Weight;
        int bare = GraphStatement.Parse("RETURN '' AS v", null).Weight;
        int blanks = GraphStatement.Parse("RETURN '' AS v" + new string(' ', length), null).Weight;
        int literal = GraphStatement.Parse("RETURN '" + new string('a', length) + "' AS v", null).Weight;
        await fixture.RowsAsync("RETURN 1 AS v", Values(("a", 1L)));
        int shortName = fixture.Plan("RETURN 1 AS v").Weight;
        await fixture.RowsAsync("RETURN 2 AS v", Values((new string('a', length), 1L)));
        int longName = fixture.Plan("RETURN 2 AS v").Weight;

        // Assert: blanks are in the text only, and the value of a literal is in the tree too.
        plan.ShouldBeGreaterThan(tree + 1000);
        entry.With(entry.Plan!, 1000).Weight.ShouldBe(tree + 1000 + sizeof(char));
        (blanks - bare).ShouldBeGreaterThanOrEqualTo(sizeof(char) * length);
        (literal - blanks).ShouldBeGreaterThanOrEqualTo(sizeof(char) * length);
        (longName - shortName).ShouldBeGreaterThanOrEqualTo(sizeof(char) * (length - 1));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should serve many sessions at the same time (#1538)")]
    public async Task ExecuteAsync_ManySessions_ShouldShareStatementsAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_k FOR (p:Person) ON (p.k)");
        string[] texts =
        [
            "MATCH (p:Person {k: $value})-[:KNOWS]->(q) RETURN p.k, q.k",
            "MATCH (p:Person) WHERE p.k < $value RETURN p.g AS g, COUNT(*) AS n, SUM(p.k) AS s ORDER BY g LIMIT $value",
            "MATCH (p:Person) WHERE EXISTS { MATCH (p)-[:KNOWS]->(q) WHERE q.k = $value } RETURN p.k, [(p)-[:KNOWS]->(q) | q.k] AS l",
        ];
        var expected = new Dictionary<(string, int), List<string>>();
        foreach (string text in texts)
        {
            for (int value = 0; value < 8; value++)
            { expected[(text, value)] = await fixture.RowsAsync(GraphQueryRequest.FromGql(text, Values(("value", (long)value)))); }
        }

        // Act: one more session changes the catalog all the time.
        using var done = new CancellationTokenSource();
        var changes = Task.Run(async () =>
        {
            await using var session = await fixture.Database.CreateSessionAsync(CancellationToken.None);
            for (int i = 0; !done.IsCancellationRequested; i++)
            { await session.ExecuteAsync(i % 2 == 0 ? "DROP INDEX by_k" : "CREATE INDEX by_k FOR (p:Person) ON (p.k)", cancellationToken: CancellationToken.None); }
        });
        await Task.WhenAll(Enumerable.Range(0, 6).Select(worker => Task.Run(async () =>
        {
            await using var session = await fixture.Database.CreateSessionAsync(CancellationToken.None);
            for (int i = 0; i < 90; i++)
            {
                string text = texts[(i + worker) % texts.Length];
                int value = (i * 5 + worker) % 8;
                (await fixture.RowsAsync(text, Values(("value", (long)value)), session)).ShouldBe(expected[(text, value)]);
            }
        })));
        await done.CancelAsync();
        await changes;

        // Assert
        foreach (string text in texts)
        {
            await fixture.RowsAsync(text, Values(("value", 1L)));
            fixture.Plan(text);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should explain what a repeated statement does now (#1538)")]
    public async Task ExecuteAsync_RepeatedExplain_ShouldFollowTheCatalogAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string query = "EXPLAIN MATCH (p:Person) WHERE p.k = $value RETURN p.k";

        // Act
        var scan = await fixture.RowsAsync(query, Values(("value", 3L)));
        await fixture.ExecuteAsync("CREATE INDEX by_k FOR (p:Person) ON (p.k)");
        var seek = await fixture.RowsAsync(query, Values(("value", 3L)));

        // Assert
        scan.ShouldNotContain(row => row.Contains("IndexSeek", StringComparison.Ordinal));
        seek.ShouldContain(row => row.Contains("IndexSeek", StringComparison.Ordinal));
        fixture.Database.Statements.Find(query).ShouldNotBeNull().Plan.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should serve the server from the same statements, a database at a time (#1538)")]
    public async Task ExecuteAsync_OverTheWire_ShouldShareTheDatabaseStatementsAsync()
    {
        // Arrange
        await using var harness = await GraphServerHarness.StartAsync();
        var database = await harness.Engine.OpenDatabaseAsync(GraphServerHarness.DatabaseName, CancellationToken.None);
        var others = await harness.Engine.CreateDatabaseAsync("others", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var second = await others.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT (:N {k: 1})-[:R]->(:N {k: 2})", cancellationToken: CancellationToken.None);
        await second.ExecuteAsync("INSERT (:N {k: 1})", cancellationToken: CancellationToken.None);
        const string scalars = "MATCH (n:N) RETURN n.k ORDER BY n.k";
        const string nodes = "MATCH (n:N) RETURN n";
        GraphStatement scalar;

        // Act / Assert: an embedded session and the server run one plan. A request for paths has its own.
        await using (var client = await harness.DialAsync())
        {
            await client.HandshakeAsync();
            (await RowsAsync(client, scalars, GraphProtocolMessageType.Execute)).ShouldBe(2);
            scalar = database.Statements.Find(scalars).ShouldNotBeNull();
            scalar.Plan.ShouldNotBeNull();
            (await RowsAsync(client, scalars, GraphProtocolMessageType.Execute)).ShouldBe(2);
            await using ((DatabaseResultSet)await session.ExecuteAsync(scalars, cancellationToken: CancellationToken.None)) { }
            database.Statements.Read(scalars).ToArray().Where(entry => entry.Text == scalars).ShouldHaveSingleItem().ShouldBeSameAs(scalar);

            await using ((DatabaseResultSet)await session.ExecuteAsync(nodes, cancellationToken: CancellationToken.None)) { }
            (await RowsAsync(client, nodes, GraphProtocolMessageType.ExecutePaths)).ShouldBe(2);
            (await RowsAsync(client, nodes, GraphProtocolMessageType.Execute)).ShouldBeNull();
            (await RowsAsync(client, nodes, GraphProtocolMessageType.ExecutePaths)).ShouldBe(2);
            database.Statements.Read(nodes).ToArray().Where(entry => entry.Text == nodes).Select(entry => entry.Plan!.Paths).ShouldBe([false, true], ignoreOrder: true);
        }
        others.Statements.Find(scalars).ShouldBeNull();
        await using ((DatabaseResultSet)await second.ExecuteAsync(scalars, cancellationToken: CancellationToken.None)) { }
        others.Statements.Find(scalars).ShouldNotBeSameAs(scalar);

        // Returns null when the server refuses the statement.
        static async Task<int?> RowsAsync(GraphProtocolClient client, string text, GraphProtocolMessageType type)
        {
            await client.SendAsync(type, GraphProtocolExecuteMessage.Create(text).Encode());
            int rows = 0;
            while (true)
            {
                var frame = (await client.ReadAsync()).ShouldNotBeNull();
                switch (frame.Type)
                {
                    case ProtocolMessageType.Error: return null;
                    case (ProtocolMessageType)GraphProtocolMessageType.ResultComplete:
                    case (ProtocolMessageType)GraphProtocolMessageType.PathsComplete: return rows;
                    case (ProtocolMessageType)GraphProtocolMessageType.ResultHeader: break;
                    default: rows++; break;
                }
            }
        }
    }
}
