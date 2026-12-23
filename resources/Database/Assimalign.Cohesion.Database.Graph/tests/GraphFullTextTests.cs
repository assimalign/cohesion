using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphFullTextTests
{
    private const string build = "CREATE FULLTEXT INDEX ix FOR (n:N|M) ON EACH [n.p,n.q]";
    private const string search = "MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'red') SCORE AS s RETURN n.k,s";

    [Fact(DisplayName = "Cohesion Test [Graph] - Full-text indexes compose with scalar and trigram indexes and ranked pipelines")]
    public async Task Execute_FullText_ShouldBindFieldsScoresAndLimits()
    {
        await using var engine = GraphDatabaseEngine.Create("rank", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:N:M {p:'red',q:'blue',k:1}),(:M {p:'blue',q:'red red',k:2}),(:N {p:3,k:3}),(:Z {p:'red',k:4})");
        await session.ExecuteAsync("CREATE INDEX scalar FOR (n:N) ON (n.p)");
        await session.ExecuteAsync("CREATE TEXT INDEX tri FOR (n:N) ON (n.p)");
        await session.ExecuteAsync(build);
        await session.ExecuteAsync("CREATE FULLTEXT INDEX also FOR (n:N) ON EACH [n.p] OPTIONS {analyzer:'english'}");
        await session.ExecuteAsync("CREATE FULLTEXT INDEX other FOR (n:N) ON EACH [n.p]");
        (await session.ExecuteAsync(build.Replace("ix FOR", "ix IF NOT EXISTS FOR", StringComparison.Ordinal))).AffectedCount.ShouldBe(0);
        var fields = await RowsAsync(session, "MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'red' LIMIT 1) RETURN n.q");
        fields.ShouldHaveSingleItem()[0].ShouldBe("red red");
        (await RowsAsync(session, search)).Select(row => row[0]).ShouldBe([2L, 1L]);
        (await RowsAsync(session, search.Replace("'red')", "'red' LIMIT 1)", StringComparison.Ordinal))).Single()[0].ShouldBe(2L);
        (await RowsAsync(session, search.Replace("'red'", "'red AND blue'", StringComparison.Ordinal))).Count.ShouldBe(2);
        (await RowsAsync(session, search.Replace("'red'", "'\"red blue\"'", StringComparison.Ordinal))).ShouldBeEmpty();
        (await RowsAsync(session, "LET q='RED' MATCH (n:N) SEARCH n IN (FULLTEXT INDEX ix FOR lower(q) LIMIT $k) SCORE AS s WHERE s>0 MATCH (m:N {k:1}) RETURN n.k,s ORDER BY s LIMIT 1",
            new Dictionary<string, object?> { ["k"] = 2 })).Single()[0].ShouldBe(1L);
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(search);
        result.Columns[1].Type.ShouldBe(DatabaseType.Float64);
        var plan = await RowsAsync(session, "EXPLAIN MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'red' LIMIT 2) RETURN n.k");
        var op = plan.Single(row => Equals(row[2], "FullTextSearch"));
        op[4].ShouldBe("ix");
        op[5]!.ToString()!.ShouldContain("analyzer=simple");
        op[5]!.ToString()!.ShouldContain("limit=2");
        var metadata = (await GraphSchema.Open(db, session).FindIndexAsync("ix")).ShouldNotBeNull();
        metadata.DefinitionIds.Count.ShouldBe(2);
        metadata.Properties.ShouldBe(["p", "q"]);
        metadata.Kind.ShouldBe(GraphIndexKind.FullText);
        var rows = await RowsAsync(session, "SHOW INDEXES");
        rows.Select(row => row[6]).Distinct().Order().ShouldBe(["EXACT", "FULLTEXT", "TEXT"]);
        rows.Count(row => Equals(row[3], "ix")).ShouldBe(4);
        await session.ExecuteAsync("DROP INDEX ix");
        (await session.ExecuteAsync("DROP INDEX ix IF EXISTS")).AffectedCount.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Visible references move on replacement and disappear on label removal")]
    public async Task Execute_Replacement_ShouldMoveEveryPostingAndLength()
    {
        await using var engine = GraphDatabaseEngine.Create("versions", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync(build);
        await session.ExecuteAsync("INSERT (:N {p:'red',k:1}),(:N {p:''}),(:N {p:2})");
        var first = (await VisibleReferencesAsync(db, "\u0001red")).Single();
        await session.ExecuteAsync("MATCH (n:N {k:1}) SET n.extra=true");
        var next = (await VisibleReferencesAsync(db, "\u0001red", first)).Single();
        next.ShouldNotBe(first);
        await session.ExecuteAsync("MATCH (n:N {k:1}) REMOVE n:N");
        (await VisibleReferencesAsync(db, "\u0001red", next)).ShouldBeEmpty();
        await session.ExecuteAsync("MATCH (n {k:1}) SET n:M");
        (await VisibleReferencesAsync(db, "\u0001red")).ShouldHaveSingleItem();
        await session.ExecuteAsync("MATCH (n:M) REMOVE n.p");
        (await VisibleReferencesAsync(db, "\u0001red")).ShouldBeEmpty();
        for (int i = 0; i < 8; i++) { db.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        var pin = await db.Coordinator.BeginSnapshotPinAsync();
        try { db.Store.FindPostings("ix", pin.Snapshot)!.GetCounters(PostingTerm.EncodeKey("\u0001red")).EntryCount.ShouldBe(1); }
        finally { await db.Coordinator.RollbackAsync(pin); }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Old snapshots retain complete generations across update, purge and drop")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_PinnedSnapshot_ShouldSeeItsOriginalPostings(bool edge)
    {
        await using var engine = GraphDatabaseEngine.Create("history", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await using var old = await db.CreateSessionAsync();
        await using var before = await db.CreateSessionAsync();
        string ddl = edge ? "CREATE FULLTEXT INDEX ix FOR ()-[r:R|S]-() ON EACH [r.p,r.q]" : build;
        string query = edge ? search.Replace("(n)", "()-[n]->()", StringComparison.Ordinal) : search;
        await session.ExecuteAsync("INSERT (a:N {k:1,p:'red'})-[:R {k:1,p:'red'}]->(b:M {k:2,p:'red'})-[:S {k:2,p:'red'}]->(a)");
        await before.ExecuteAsync("BEGIN");
        await session.ExecuteAsync(ddl);
        await Refuse(before, query, "CG01026");
        await before.ExecuteAsync("ROLLBACK");
        await old.ExecuteAsync("BEGIN");
        await session.ExecuteAsync(edge ? "MATCH ()-[r:R]->() SET r.p='blue'" : "MATCH (n:N) SET n.p='blue'");
        await session.ExecuteAsync(edge ? "MATCH ()-[r:S]->() DELETE r" : "MATCH (n:M) DETACH DELETE n");
        (await RowsAsync(session, query)).ShouldBeEmpty();
        (await RowsAsync(old, query)).Select(row => row[0]).ShouldBe([1L, 2L]);
        await session.ExecuteAsync("DROP INDEX ix");
        db.Coordinator.RunVersionPurgePass(CancellationToken.None);
        (await RowsAsync(old, query)).Select(row => row[0]).ShouldBe([1L, 2L]);
        await session.ExecuteAsync(ddl);
        await old.ExecuteAsync("ROLLBACK");
        (await RowsAsync(old, query)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Restore posting receipts on savepoint and transaction rollback")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_Rollback_ShouldRestoreRankAndLengths(bool edge)
    {
        await using var engine = GraphDatabaseEngine.Create("undo", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync(edge ? "CREATE FULLTEXT INDEX ix FOR ()-[r:R]-() ON EACH [r.p]" : build);
        await session.ExecuteAsync("INSERT (:N {p:'red'})-[:R {p:'red'}]->(:M)");
        string query = edge ? "MATCH (a)-[n:R]->(b) SEARCH n IN (FULLTEXT INDEX ix FOR 'red') SCORE AS s RETURN s" : search;
        var original = (await RowsAsync(session, query)).Single();
        await session.ExecuteAsync("BEGIN");
        await session.ExecuteAsync("SAVEPOINT pointA");
        await session.ExecuteAsync(edge ? "MATCH ()-[r:R]->() SET r.p='blue'" : "MATCH (n:N) SET n.p='blue'");
        (await RowsAsync(session, query)).ShouldBeEmpty();
        await session.ExecuteAsync("ROLLBACK TO pointA");
        (await RowsAsync(session, query)).Single().ShouldBe(original);
        await session.ExecuteAsync("MATCH (n:N) DETACH DELETE n");
        (await RowsAsync(session, query)).ShouldBeEmpty();
        await session.ExecuteAsync("ROLLBACK");
        (await RowsAsync(session, query)).Single().ShouldBe(original);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Dropping a shared owner requires an explicit index drop")]
    [InlineData(false, "A", false)]
    [InlineData(false, "B", false)]
    [InlineData(true, "A", false)]
    [InlineData(true, "B", false)]
    [InlineData(false, "A", true)]
    [InlineData(false, "B", true)]
    [InlineData(true, "A", true)]
    [InlineData(true, "B", true)]
    public async Task Execute_SharedOwnerDrop_ShouldPreserveEveryIndex(bool edge, string owner, bool typed)
    {
        await using var engine = GraphDatabaseEngine.Create("ownership", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        var schema = GraphSchema.Open(db, session);
        string other = owner == "A" ? "B" : "A";
        string target = edge ? "()-[x:A|B]-()" : "(x:A|B)";
        string sole = edge ? $"()-[x:{owner}]-()" : $"(x:{owner})";
        string match = edge ? "()-[x]->()" : "(x)";
        string query = $"MATCH {match} SEARCH x IN (FULLTEXT INDEX ix FOR 'red') RETURN x.p";
        await session.ExecuteAsync(edge ? $"INSERT ()-[:{other} {{p:'red'}}]->()" : $"INSERT (:{other} {{p:'red'}})");
        await session.ExecuteAsync($"CREATE FULLTEXT INDEX alone FOR {sole} ON EACH [x.p]");
        await session.ExecuteAsync($"CREATE FULLTEXT INDEX ix FOR {target} ON EACH [x.p]");
        var before = await schema.GetIndexesAsync();

        var error = await Should.ThrowAsync<DatabaseException>(Drop);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        error.Message.ShouldContain("'ix'");
        error.Message.ShouldContain("Drop the index first");
        (await schema.GetIndexesAsync()).ShouldBe(before);
        (await RowsAsync(session, query)).ShouldHaveSingleItem()[0].ShouldBe("red");
        (await RowsAsync(session, $"MATCH {match} SEARCH x IN (FULLTEXT INDEX alone FOR 'red') RETURN x.p")).ShouldBeEmpty();

        await session.ExecuteAsync("DROP INDEX ix");
        await Drop();
        (await schema.GetIndexesAsync()).ShouldBeEmpty();
        if (edge) { (await schema.GetRelationshipTypesAsync()).ShouldHaveSingleItem().Name.ShouldBe(other); }
        else { (await schema.GetLabelsAsync()).ShouldHaveSingleItem().Name.ShouldBe(other); }
        var pin = await db.Coordinator.BeginSnapshotPinAsync();
        try { db.Store.FindPostings("alone", pin.Snapshot).ShouldBeNull(); }
        finally { await db.Coordinator.RollbackAsync(pin); }

        async Task Drop()
        {
            if (!typed) { await session.ExecuteAsync((edge ? "DROP RELATIONSHIP TYPE " : "DROP LABEL ") + owner); }
            else if (edge) { await schema.DropRelationshipTypeAsync(owner); }
            else { await schema.DropLabelAsync(owner); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Null, empty and unmatched queries have no search rows")]
    [InlineData("NULL")]
    [InlineData("''")]
    [InlineData("'   '")]
    [InlineData("'missing'")]
    public async Task Execute_EmptySearch_ShouldReturnNoRows(string expression)
    {
        await using var engine = GraphDatabaseEngine.Create("empty", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync(build);
        await session.ExecuteAsync("INSERT (:N {p:'red',k:1})");
        (await RowsAsync(session, search)).ShouldHaveSingleItem();
        (await RowsAsync(session, search.Replace("'red'", expression, StringComparison.Ordinal))).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - SEARCH sees prior statements and rolls back with the transaction")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_PriorWrite_ShouldRequireStatementBoundary(bool edge)
    {
        await using var engine = GraphDatabaseEngine.Create("writes", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        string target = edge ? "()-[x:R]-()" : "(x:N)";
        string match = edge ? "()-[x:R]->()" : "(x:N)";
        string query = $"MATCH {match} SEARCH x IN (FULLTEXT INDEX ix FOR 'red') RETURN x.p";
        const string insert = "INSERT (:N {p:'red'})-[:R {p:'red'}]->(:M)";
        await session.ExecuteAsync($"CREATE FULLTEXT INDEX ix FOR {target} ON EACH [x.p]");
        await Refuse(session, insert + " " + query, "CK00001");
        (await RowsAsync(session, "MATCH (n:N) RETURN n.p")).ShouldBeEmpty();

        await session.ExecuteAsync("BEGIN");
        await session.ExecuteAsync(insert);
        (await RowsAsync(session, query)).ShouldHaveSingleItem()[0].ShouldBe("red");
        await session.ExecuteAsync("ROLLBACK");
        (await RowsAsync(session, query)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Numeric replacements and detach delete clear posting references and lengths")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Execute_LeavingIndex_ShouldRemoveTextMembership(bool edge, bool detach)
    {
        await using var engine = GraphDatabaseEngine.Create("membership", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        string target = edge ? "()-[x:R]-()" : "(x:N)";
        string match = edge ? "()-[x:R]->()" : "(x:N)";
        string query = $"MATCH {match} SEARCH x IN (FULLTEXT INDEX ix FOR 'red') RETURN x.p";
        await session.ExecuteAsync($"CREATE FULLTEXT INDEX ix FOR {target} ON EACH [x.p]");
        await session.ExecuteAsync("INSERT (:N {p:'red'})-[:R {p:'red'}]->(:M)");
        (await RowsAsync(session, query)).ShouldHaveSingleItem();
        ulong old = (await VisibleReferencesAsync(db, "red")).ShouldHaveSingleItem();

        await session.ExecuteAsync(detach ? "MATCH (n:N) DETACH DELETE n" : $"MATCH {match} SET x.p=42");
        (await RowsAsync(session, query)).ShouldBeEmpty();
        (await VisibleReferencesAsync(db, "red", old)).ShouldBeEmpty();
        var rows = await RowsAsync(session, $"MATCH {match} RETURN x.p");
        if (detach) { rows.ShouldBeEmpty(); }
        else { rows.ShouldHaveSingleItem()[0].ShouldBe(42L); }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Search diagnostics and closed type schema discovery")]
    public async Task Execute_InvalidTarget_ShouldRefuseAtPlanning()
    {
        await using var engine = GraphDatabaseEngine.Create("refusals", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {} CLOSED");
        await Refuse(session, build + " OPTIONS {analyzer:'unknown'}", "CG03015");
        await Refuse(session, "EXPLAIN " + search, "CG01026");
        await session.ExecuteAsync("CREATE INDEX ix FOR (n:N) ON (n.p)");
        await Refuse(session, "EXPLAIN " + search, "CG01026");
        await session.ExecuteAsync("DROP INDEX ix");
        await session.ExecuteAsync(build);
        await session.ExecuteAsync("CREATE FULLTEXT INDEX FOR ()-[r:R]-() ON EACH [r.x]");
        await Refuse(session, "EXPLAIN MATCH ()-[r]->() SEARCH r IN (FULLTEXT INDEX ix FOR 'red') RETURN r", "CG01026");
        await Refuse(session, "INSERT (:N {p:'red'})", "CG03014");
        foreach (var text in new[] { "red~", "red?", "p:red", "red^2", "red*" + "*", "[a TO b]", "red AND" })
        {
            var error = await Refuse(session, search.Replace("'red'", $"'{text}'", StringComparison.Ordinal), "CG02018");
            error.Message.ShouldContain("UTF-16 offset");
        }
        await Refuse(session, "DROP LABEL M", "CG03003");
        (await GraphSchema.Open(db, session).FindIndexAsync("ix")).ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement failure after physical posting changes restores both terms and lengths")]
    public async Task Execute_FailedReplacement_ShouldUndoEveryPostingBeforeReturning()
    {
        await using var engine = GraphDatabaseEngine.Create("undo", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync(build);
        await session.ExecuteAsync("INSERT (:N {k:1,p:'red'})");
        await session.ExecuteAsync("BEGIN");
        bool applied = false;
        db.Store.AfterTextIndexMutation = stage => applied |= stage == "posting-insert";
        db.Store.AfterApply = () =>
        {
            if (applied) { throw new InvalidOperationException("Interrupted after posting changes"); }
        };
        try
        { await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("MATCH (n:N) SET n.p='blue blue'")); }
        finally
        {
            db.Store.AfterApply = null;
            db.Store.AfterTextIndexMutation = null;
        }
        applied.ShouldBeTrue();
        await session.ExecuteAsync("ROLLBACK");
        (await RowsAsync(session, search)).ShouldHaveSingleItem()[0].ShouldBe(1L);
        (await RowsAsync(session, search.Replace("'red'", "'blue'", StringComparison.Ordinal))).ShouldBeEmpty();
        var pin = await db.Coordinator.BeginSnapshotPinAsync();
        try
        {
            var index = db.Store.FindPostings("ix", pin.Snapshot)!;
            index.GetCounters(PostingTerm.EncodeKey("\u0001red")).ShouldBe(new PostingCounters(1, 1, 1));
            index.GetCounters(PostingTerm.EncodeKey("\u0001blue")).PostingCount.ShouldBe(0);
        }
        finally { await db.Coordinator.RollbackAsync(pin); }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Publication follows the last build chunk and includes a queued writer")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_ConcurrentBuild_ShouldIncludeQueuedWriter(bool edge)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        await using var engine = GraphDatabaseEngine.Create("concurrent", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph", token);
        await using var writer = await db.CreateSessionAsync(token);
        await using var builder = await db.CreateSessionAsync(token);
        await using var reader = await db.CreateSessionAsync(token);
        await builder.ExecuteAsync("INSERT (:N {p:'red',k:1})-[:R {p:'red',k:1}]->(:Sink)", cancellationToken: token);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        db.Store.AfterTextIndexMutation = stage =>
        { if (stage == "build-chunk") { entered.Set(); release.Wait(token); } };
        using var waits = GraphTypeReviewRegressionTests.RecordLockWaits();
        string ddl = edge ? "CREATE FULLTEXT INDEX ix FOR ()-[n:R]-() ON EACH [n.p]" : build;
        string query = edge ? search.Replace("(n)", "()-[n]->()", StringComparison.Ordinal) : search;
        var create = Task.Run(async () => await builder.ExecuteAsync(ddl, cancellationToken: token), token);
        Task<DatabaseResult>? queued = null;
        try
        {
            entered.Wait(token);
            await Refuse(reader, query, "CG01026");
            queued = writer.ExecuteAsync("INSERT (:N {p:'red',k:2})-[:R {p:'red',k:2}]->(:Sink)", cancellationToken: token).AsTask();
            GraphTypeReviewRegressionTests.AssertWriterWait(waits);
            queued.IsCompleted.ShouldBeFalse();
        }
        finally { release.Set(); }
        try { await create; await queued!; }
        finally { db.Store.AfterTextIndexMutation = null; }
        (await RowsAsync(reader, query)).Select(row => row[0]).ShouldBe([1L, 2L]);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A snapshot writer maintains both generations on index name reuse")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_SnapshotWriter_ShouldMaintainPinnedAndNewGenerations(bool edge)
    {
        await using var engine = GraphDatabaseEngine.Create("pinned", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var current = await db.CreateSessionAsync();
        await using var old = await db.CreateSessionAsync();
        string ddl = edge ? "CREATE FULLTEXT INDEX ix FOR ()-[n:R]-() ON EACH [n.p]" : "CREATE FULLTEXT INDEX ix FOR (n:N) ON EACH [n.p]";
        string query = edge ? search.Replace("(n)", "()-[n]->()", StringComparison.Ordinal) : search;
        await current.ExecuteAsync("INSERT (:N {p:'red',q:'blue',k:1})-[:R {p:'red',q:'blue',k:1}]->(:Sink)");
        await current.ExecuteAsync(ddl);
        await old.ExecuteAsync("BEGIN");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        db.Store.AfterTextIndexMutation = stage =>
        {
            if (stage == "drop-tree") { entered.Set(); release.Wait(guard.Token); }
        };
        var drop = Task.Run(async () => await current.ExecuteAsync("DROP INDEX ix", cancellationToken: guard.Token), guard.Token);
        try
        {
            entered.Wait(guard.Token);
            (await RowsAsync(old, query)).ShouldHaveSingleItem();
        }
        finally { release.Set(); }
        try { await drop; }
        finally { db.Store.AfterTextIndexMutation = null; }
        (await RowsAsync(old, query)).ShouldHaveSingleItem();
        await current.ExecuteAsync(ddl.Replace("[n.p]", "[n.q]", StringComparison.Ordinal));
        await old.ExecuteAsync(edge ? "MATCH ()-[r:R]->() SET r.p='blue',r.q='red'" : "MATCH (r:N) SET r.p='blue',r.q='red'");
        (await RowsAsync(old, query)).ShouldBeEmpty();
        (await RowsAsync(old, query.Replace("'red'", "'blue'", StringComparison.Ordinal))).ShouldHaveSingleItem();
        (await RowsAsync(current, query)).ShouldBeEmpty();
        await old.ExecuteAsync("COMMIT");
        (await RowsAsync(current, query)).ShouldHaveSingleItem();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Generated names, English stop words and dictionary limits are stable")]
    public async Task Execute_AnalyzerAndPrefix_ShouldUseDeclaredPolicy()
    {
        await using var engine = GraphDatabaseEngine.Create("dictionary", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        const string ddl = "CREATE FULLTEXT INDEX FOR (n:N) ON EACH [n.p] OPTIONS {analyzer:'english'}";
        await session.ExecuteAsync(ddl);
        string name = (await GraphSchema.Open(db, session).GetIndexesAsync()).Single().Name;
        name.ShouldStartWith("index_");
        await session.ExecuteAsync("DROP INDEX " + name);
        await session.ExecuteAsync("CREATE FULLTEXT INDEX FOR (x:N) ON EACH [x.p] OPTIONS {analyzer:'english'}");
        (await GraphSchema.Open(db, session).GetIndexesAsync()).Single().Name.ShouldBe(name);
        await session.ExecuteAsync("INSERT (:N {p:'running',k:1}),(:N {p:'the',k:2}),(:N {p:'',k:3})");
        string query = $"MATCH (n) SEARCH n IN (FULLTEXT INDEX {name} FOR $q) RETURN n.k";
        (await RowsAsync(session, query, new Dictionary<string, object?> { ["q"] = "run" })).Single()[0].ShouldBe(1L);
        (await RowsAsync(session, query, new Dictionary<string, object?> { ["q"] = "the" })).ShouldBeEmpty();
        var pin = await db.Coordinator.BeginSnapshotPinAsync();
        try
        {
            db.Store.FindPostings(name, pin.Snapshot)!.GetCounters(PostingTerm.EncodeKey("run")).EntryCount.ShouldBe(3);
        }
        finally { await db.Coordinator.RollbackAsync(pin); }
        await session.ExecuteAsync("DROP INDEX " + name);
        await session.ExecuteAsync("CREATE FULLTEXT INDEX ix FOR (n:N) ON EACH [n.p]");
        var words = string.Join(' ', Enumerable.Range(0, 129).Select(i => "word" + i));
        await session.ExecuteAsync("INSERT (:N {p:$p})", new Dictionary<string, object?> { ["p"] = words });
        await Refuse(session, search.Replace("'red'", "'wor*'", StringComparison.Ordinal), "CG02019");
        await Refuse(session, search.Replace("'red'", "1", StringComparison.Ordinal), "CG02013");
        await Refuse(session, search.Replace("'red'", "'red' LIMIT 2147483648", StringComparison.Ordinal), "CG02013");
        await Refuse(session, "MATCH (n:N) MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'red') RETURN n", "CK00001");
        await Refuse(session, "CREATE FULLTEXT INDEX ix FOR (n:N) ON EACH [n.p]", "CG03008");
        await session.ExecuteAsync("BEGIN");
        await Refuse(session, "DROP INDEX ix", "CG04025");
        await session.ExecuteAsync("ROLLBACK");
    }

    private static async Task<List<ulong>> VisibleReferencesAsync(GraphDatabase db, string key, ulong? removed = null)
    {
        var reader = await db.Coordinator.BeginSnapshotPinAsync();
        try
        {
            var index = db.Store.FindPostings("ix", reader.Snapshot)!;
            if (removed is { } old) { index.GetDocumentLength(reader.Snapshot, old).ShouldBeNull(); }
            var references = new List<ulong>();
            await using var cursor = index.OpenCursor(reader.Snapshot, PostingTerm.EncodeKey(key));
            while (await cursor.MoveNextAsync())
            {
                index.GetDocumentLength(reader.Snapshot, cursor.CurrentEntryReference).ShouldBe(1);
                references.Add(cursor.CurrentEntryReference);
            }
            return references;
        }
        finally { await db.Coordinator.RollbackAsync(reader); }
    }

    private static async Task<DatabaseException> Refuse(GraphDatabaseSession session, string source, string code)
    {
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(source));
        error.Diagnostics.ShouldContain(item => item.Code == code, error.Message);
        return error;
    }
}
