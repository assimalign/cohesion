using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphVectorTests
{
    private const string ddl = "CREATE VECTOR INDEX ix FOR (n:N) ON n.v OPTIONS {dimension:2}";
    private const string search = "MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1,0] LIMIT 10) SCORE AS s RETURN n.k,s";

    [Fact(DisplayName = "Cohesion Test [Graph] - Vector names, kinds, targets and options survive introspection")]
    public async Task Execute_VectorDefinitions_ShouldShareTargetsAndCascade()
    {
        await using var engine = GraphDatabaseEngine.Create("schema", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        var schema = GraphSchema.Open(db, session);
        await session.ExecuteAsync("CREATE FULLTEXT INDEX ft FOR (n:N) ON EACH [n.v]");
        await session.ExecuteAsync(ddl);
        await session.ExecuteAsync("CREATE VECTOR INDEX other FOR (n:N) ON n.v OPTIONS {dimension:3,similarity:'EUCLIDEAN'}");
        await session.ExecuteAsync("CREATE VECTOR INDEX edge FOR ()-[r:R]-() ON r.v OPTIONS {dimension:2}");
        await session.ExecuteAsync("CREATE VECTOR INDEX FOR (n:N) ON n.v OPTIONS {dimension:2}");
        var generated = (await schema.GetIndexesAsync()).Single(i => i.Name.StartsWith("index_", StringComparison.Ordinal));
        generated.Dimension.ShouldBe(2);
        generated.Similarity.ShouldBe(GraphVectorSimilarity.Cosine);
        generated.Kind.ShouldBe(GraphIndexKind.Vector);
        (await session.ExecuteAsync("CREATE VECTOR INDEX IF NOT EXISTS FOR (a:N) ON a.v OPTIONS {similarity:'COSINE',dimension:2}")).AffectedCount.ShouldBe(0);
        var rows = await RowsAsync(session, "SHOW INDEXES");
        rows.Count.ShouldBe(5);
        rows.Single(row => Equals(row[3], "other"))[6..].ShouldBe(new object?[] { "VECTOR", "NODE", null, 3, "euclidean" });
        rows.Single(row => Equals(row[3], "edge"))[6..].ShouldBe(new object?[] { "VECTOR", "RELATIONSHIP", null, 2, "cosine" });
        rows.Single(row => Equals(row[3], "ft"))[9..].ShouldAllBe(value => value == null);
        await Refuse(session, "EXPLAIN " + search.Replace("ix", "ft"), "CG01026");
        await Refuse(session, "EXPLAIN " + search.Replace("ix", "edge"), "CG01026");
        await Refuse(session, "EXPLAIN MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'a') RETURN n", "CG01026");
        await session.ExecuteAsync("DROP INDEX ix");
        (await session.ExecuteAsync("DROP INDEX ix IF EXISTS")).AffectedCount.ShouldBe(0);
        await Refuse(session, "EXPLAIN " + search, "CG01026");
        await session.ExecuteAsync("DROP LABEL N");
        await session.ExecuteAsync("DROP RELATIONSHIP TYPE R");
        (await schema.GetIndexesAsync()).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Vector index names ignore property parentheses and direction")]
    [InlineData("(n:N)", "(n:N)")]
    [InlineData("()-[n:R]-()", "()-[n:R]-()")]
    [InlineData("()-[n:R]-()", "()-[n:R]->()")]
    [InlineData("()-[n:R]-()", "()<-[n:R]-()")]
    [InlineData("()-[n:R]-()", "()<-[n:R]->()")]
    public async Task Execute_EquivalentVectorTargets_ShouldGenerateSameName(string canonical, string alternate)
    {
        await using var engine = GraphDatabaseEngine.Create("names", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        var schema = GraphSchema.Open(db, session);

        await session.ExecuteAsync($"CREATE VECTOR INDEX FOR {canonical} ON (n.v) OPTIONS {{dimension:2}}");
        string name = (await schema.GetIndexesAsync()).Single().Name;
        await session.ExecuteAsync("DROP INDEX " + name);
        await session.ExecuteAsync($"CREATE VECTOR INDEX FOR {alternate} ON n.v OPTIONS {{dimension:2}}");

        (await schema.GetIndexesAsync()).Single().Name.ShouldBe(name);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Vector search validates literals and parameters and matches exact functions")]
    public async Task Execute_Similarity_ShouldRankAndValidate()
    {
        await using var engine = GraphDatabaseEngine.Create("score", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:N {k:1,v:vector([1,0])}),(:N {k:2,v:vector([0,1])}),(:N {k:3,v:vector([-1,0])}),(:N {k:4,v:vector([0,0])}),(:N {k:5,v:vector([1])}),(:N {k:6,v:'x'}),(:N {k:7}),(:Else {k:8,v:vector([1,0])})");
        await session.ExecuteAsync(ddl);
        await session.ExecuteAsync("CREATE VECTOR INDEX l2 FOR (n:N) ON n.v OPTIONS {dimension:2,similarity:'euclidean'}");
        var rows = await RowsAsync(session, search);
        rows.Select(r => r[1]).ShouldBe([1d, 0.5d, 0d]);
        var parameters = new Dictionary<string, object?> { ["q"] = DatabaseVector.Create([1, 0]), ["k"] = 10 };
        var distance = await RowsAsync(session, "LET q=$q MATCH (n) SEARCH n IN (VECTOR INDEX l2 FOR q LIMIT $k) SCORE AS s RETURN n.k,s,vector.similarity.euclidean(q,n.v)", parameters);
        distance.Select(r => r[0]).ShouldBe([1L, 4L, 2L, 3L]);
        distance.Select(r => r[1]).ShouldBe(distance.Select(r => r[2]));
        ((double)distance.Last()[1]!).ShouldBe(0.2d, 1e-14);
        (await RowsAsync(session, "RETURN vector.similarity.cosine(NULL,vector([0])),vector.similarity.euclidean(vector([2]),NULL)")).Single().ShouldAllBe(value => value == null);
        await Refuse(session, "RETURN vector.similarity.cosine(vector([1]),vector([0]))", "CG02013");
        await Refuse(session, "RETURN vector.similarity.euclidean(vector([1]),vector([0,1]))", "CG02013");
        await Refuse(session, "RETURN vector.similarity.cosine(vector([1]),[1])", "CG03003");
        foreach (var value in new[] { "'x'", "[1]", "vector([0,0])", "[1,NULL]", "[]", "false" })
        { await Refuse(session, "EXPLAIN " + search.Replace("[1,0]", value), "CG02013"); }
        await Refuse(session, search.Replace("LIMIT 10", "LIMIT 4097"), "CG02013");
        foreach (object? invalid in new object?[] { -1, 4097, 1.5, "3", null })
        {
            parameters["k"] = invalid;
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await RowsAsync(session, search.Replace("LIMIT 10", "LIMIT $k"), parameters));
            failure.Diagnostics.ShouldContain(d => d.Code == "CG02013");
        }
        (await RowsAsync(session, search.Replace("LIMIT 10", "LIMIT 4096"))).Count.ShouldBe(3);
        (await RowsAsync(session, search.Replace("[1,0]", "NULL"))).ShouldBeEmpty();
        (await RowsAsync(session, search.Replace("LIMIT 10", "LIMIT 0"))).ShouldBeEmpty();
        foreach (object value in new object[] { "text", new float[] { 1 }, DatabaseVector.Create([0, 0]) })
        {
            parameters["q"] = value;
            var error = await Should.ThrowAsync<DatabaseException>(async () => await RowsAsync(session, search.Replace("[1,0]", "$q"), parameters));
            error.Diagnostics.ShouldContain(d => d.Code == "CG02013");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Equal scores follow element identity after slot order changes")]
    public async Task Execute_TiedScores_ShouldPreferLowestIdsAfterReplacement()
    {
        await using var engine = GraphDatabaseEngine.Create("ties", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("FOR k IN [1,2,3,4] INSERT (:N {k:k,v:vector([1,0])})");
        await session.ExecuteAsync(ddl);
        await session.ExecuteAsync("MATCH (n:N) WHERE n.k=1 SET n.changed=true");
        string query = search.Replace("LIMIT 10", "LIMIT 2");
        (await RowsAsync(session, query)).Select(row => row[0]).ShouldBe([1L, 2L]);
        var plan = (await RowsAsync(session, "EXPLAIN " + query)).Single(row => Equals(row[2], "VectorSearch"));
        plan[5]!.ToString()!.ShouldContain("in_scan_filter=False");
        db.Store.VectorVisitLimit = 1;
        (await RowsAsync(session, query)).Select(row => row[0]).ShouldBe([1L, 2L]);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Vector filters run before the page and the outer predicate runs after it")]
    public async Task Execute_Filter_ShouldFillSelectivePage()
    {
        await using var engine = GraphDatabaseEngine.Create("filter", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("FOR k IN [" + string.Join(',', Enumerable.Range(1, 320)) + "] INSERT (:N {k:k,v:vector([1,k])})");
        await session.ExecuteAsync("MATCH (n:N) WHERE n.k>310 SET n:Rare");
        await session.ExecuteAsync(ddl);
        const string filtered = "MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1,0] WHERE n.k > $min LIMIT 3) SCORE AS s RETURN n.k,s";
        var parameters = new Dictionary<string, object?> { ["min"] = 310L };
        (await RowsAsync(session, filtered, parameters)).Select(row => row[0]).ShouldBe([311L, 312L, 313L]);
        (await RowsAsync(session, "MATCH (n:N&Rare) SEARCH n IN (VECTOR INDEX ix FOR [1,0] LIMIT 3) RETURN n.k")).Select(row => row[0]).ShouldBe([311L, 312L, 313L]);
        (await RowsAsync(session, search.Replace("RETURN", "WHERE n.k>310 RETURN"))).ShouldBeEmpty();
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("LET other=1 " + filtered.Replace("$min", "other")));
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CG01016");
        diagnostic.Message.ShouldBe("The inner vector SEARCH filter cannot reference 'other'. Only the search variable, parameters and literals are in scope.");
        var plan = (await RowsAsync(session, "EXPLAIN " + filtered, parameters)).Single(row => Equals(row[2], "VectorSearch"));
        plan[4].ShouldBe("ix");
        plan[5]!.ToString()!.ShouldContain("similarity=cosine");
        plan[5]!.ToString()!.ShouldContain("k=3");
        plan[5]!.ToString()!.ShouldContain("in_scan_filter=True");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Endpoint labels admit relationships before taking the vector page")]
    [InlineData("()-[r]->(:Hot)")]
    [InlineData("(:Hot)<-[r]-()")]
    [InlineData("(:Hot)-[r]-()")]
    public async Task Execute_EndpointLabels_ShouldFillRelationshipPage(string pattern)
    {
        await using var engine = GraphDatabaseEngine.Create("endpoints", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:Start)-[:R {k:1,v:vector([1,0])}]->(:Cold),(:Start)-[:R {k:2,v:vector([0,1])}]->(:Hot)");
        await session.ExecuteAsync("CREATE VECTOR INDEX ix FOR ()-[r:R]-() ON r.v OPTIONS {dimension:2}");
        string query = "MATCH " + pattern + " SEARCH r IN (VECTOR INDEX ix FOR [1,0] LIMIT 1) RETURN r.k";
        var plan = (await RowsAsync(session, "EXPLAIN " + query)).Single(row => Equals(row[2], "VectorSearch"));
        plan[5]!.ToString()!.ShouldContain("in_scan_filter=True");
        (await RowsAsync(session, query)).Single()[0].ShouldBe(2L);
        db.Store.VectorVisitLimit = 1;
        (await RowsAsync(session, query)).Single()[0].ShouldBe(2L);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A truncated traversal ranks all qualifying versions exactly")]
    public async Task Execute_VisitBound_ShouldReplacePartialPage()
    {
        await using var engine = GraphDatabaseEngine.Create("bounded", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync(ddl);
        await session.ExecuteAsync("FOR k IN [1,2,3,4,5,6] INSERT (:N {k:k,v:vector([1,k])})");
        db.Store.VectorVisitLimit = 2;
        var rows = await RowsAsync(session, search.Replace("LIMIT 10", "WHERE n.k>2 LIMIT 3"));
        rows.Select(row => row[0]).ShouldBe([3L, 4L, 5L]);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Each replacement retires the previous physical vector reference")]
    public async Task Execute_Replacement_ShouldMoveReferences()
    {
        await using var engine = GraphDatabaseEngine.Create("replace", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync(ddl);
        await session.ExecuteAsync("INSERT (:N {k:1,v:vector([1,0])})");
        ulong previous = (await ReferencesAsync()).Single();
        await session.ExecuteAsync("MATCH (n:N) SET n.k=2");
        (await ReferencesAsync()).ShouldHaveSingleItem().ShouldNotBe(previous);
        await session.ExecuteAsync("MATCH (n:N) REMOVE n:N");
        (await ReferencesAsync()).ShouldBeEmpty();
        await session.ExecuteAsync("MATCH (n) SET n:N");
        (await ReferencesAsync()).ShouldHaveSingleItem();
        foreach (string value in new[] { "vector([1])", "'text'", "NULL", "vector([0,0])" })
        {
            await session.ExecuteAsync("MATCH (n:N) SET n.v=" + value);
            (await ReferencesAsync()).ShouldBeEmpty();
            await session.ExecuteAsync("MATCH (n:N) SET n.v=vector([1,0])");
        }
        await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("MATCH (n:N) SET n.v=[1,2]"));
        (await ReferencesAsync()).ShouldHaveSingleItem();
        await session.ExecuteAsync("MATCH (n:N) REMOVE n.v");
        (await ReferencesAsync()).ShouldBeEmpty();

        async Task<ulong[]> ReferencesAsync()
        {
            var reader = await db.Coordinator.BeginSnapshotPinAsync();
            try
            {
                var index = db.Store.FindVectorIndex("ix", reader.Snapshot)!;
                return index.Search(reader.Snapshot, DatabaseVector.Create([1, 0]), 10).ToArray().Select(m => m.EntryReference).ToArray();
            }
            finally { await db.Coordinator.RollbackAsync(reader); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Pinned vector generations survive replacement, deletion, purge, drop and reuse")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_PinnedSnapshot_ShouldRetainVisibleVersions(bool edge)
    {
        await using var engine = GraphDatabaseEngine.Create("visibility", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await using var old = await db.CreateSessionAsync();
        string build = edge ? "CREATE VECTOR INDEX ix FOR ()-[n:R]-() ON n.v OPTIONS {dimension:2}" : ddl;
        string query = edge ? search.Replace("(n)", "()-[n]->()") : search;
        string pattern = edge ? "MATCH ()-[n:R]->()" : "MATCH (n:N)";
        await session.ExecuteAsync("FOR k IN [1,2] INSERT (:N {k:k,v:vector([1,0])})-[:R {k:k,v:vector([1,0])}]->(:Sink)");
        await old.ExecuteAsync("BEGIN");
        await session.ExecuteAsync(build);
        await Refuse(old, query, "CG01026");
        await old.ExecuteAsync("ROLLBACK");
        await old.ExecuteAsync("BEGIN");
        await session.ExecuteAsync(pattern + " WHERE n.k=1 SET n.v=vector([0,1])");
        await session.ExecuteAsync(pattern + " WHERE n.k=2 " + (edge ? "DELETE n" : "DETACH DELETE n"));
        (await RowsAsync(session, query)).Single()[1].ShouldBe(0.5d);
        for (int pass = 0; pass < 2; pass++)
        {
            db.Coordinator.RunVersionPurgePass(CancellationToken.None);
            var rows = await RowsAsync(old, query);
            rows.Select(row => row[0]).ShouldBe([1L, 2L]);
            rows.Select(row => row[1]).ShouldBe([1d, 1d]);
            if (pass == 0) { await session.ExecuteAsync("DROP INDEX ix"); }
        }
        await session.ExecuteAsync(build);
        (await RowsAsync(old, query)).Count.ShouldBe(2);
        await old.ExecuteAsync("ROLLBACK");
        await session.ExecuteAsync("BEGIN");
        await session.ExecuteAsync("SAVEPOINT saved");
        await session.ExecuteAsync(pattern + " SET n.v=vector([-1,0])");
        (await RowsAsync(session, query)).Single()[1].ShouldBe(0d);
        await session.ExecuteAsync("ROLLBACK TO saved");
        (await RowsAsync(session, query)).Single()[1].ShouldBe(0.5d);
        await session.ExecuteAsync("MATCH (n:N) DETACH DELETE n");
        (await RowsAsync(session, query)).ShouldBeEmpty();
        await session.ExecuteAsync("ROLLBACK");
        (await RowsAsync(session, query)).Single()[1].ShouldBe(0.5d);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Vector publication waits for durable chunks and includes a queued writer")]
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
        await builder.ExecuteAsync("INSERT (:N {v:vector([1,0]),k:1})-[:R {v:vector([1,0]),k:1}]->(:Sink)", cancellationToken: token);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        db.Store.AfterTextIndexMutation = stage =>
        { if (stage == "build-chunk") { entered.Set(); release.Wait(token); } };
        using var waits = GraphTypeReviewRegressionTests.RecordLockWaits();
        string build = edge ? "CREATE VECTOR INDEX ix FOR ()-[n:R]-() ON n.v OPTIONS {dimension:2}" : ddl;
        string query = edge ? search.Replace("(n)", "()-[n]->()", StringComparison.Ordinal) : search;
        var create = Task.Run(async () => await builder.ExecuteAsync(build, cancellationToken: token), token);
        Task<DatabaseResult>? queued = null;
        try
        {
            entered.Wait(token);
            await Refuse(reader, query, "CG01026");
            queued = writer.ExecuteAsync("INSERT (:N {v:vector([1,0]),k:2})-[:R {v:vector([1,0]),k:2}]->(:Sink)", cancellationToken: token).AsTask();
            GraphTypeReviewRegressionTests.AssertWriterWait(waits);
            queued.IsCompleted.ShouldBeFalse();
        }
        finally { release.Set(); }
        try { await create; await queued!; }
        finally { db.Store.AfterTextIndexMutation = null; }
        (await RowsAsync(reader, query)).Select(row => row[0]).ShouldBe([1L, 2L]);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A snapshot writer maintains both vector generations on index name reuse")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_SnapshotWriter_ShouldMaintainPinnedAndNewGenerations(bool edge)
    {
        await using var engine = GraphDatabaseEngine.Create("pinned", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var current = await db.CreateSessionAsync();
        await using var old = await db.CreateSessionAsync();
        string build = edge ? "CREATE VECTOR INDEX ix FOR ()-[n:R]-() ON n.v OPTIONS {dimension:2}" : ddl;
        string query = edge ? search.Replace("(n)", "()-[n]->()", StringComparison.Ordinal) : search;
        await current.ExecuteAsync("INSERT (:N {v:vector([1,0]),q:vector([0,1]),k:1})-[:R {v:vector([1,0]),q:vector([0,1]),k:1}]->(:Sink)");
        await current.ExecuteAsync(build);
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
        await current.ExecuteAsync(build.Replace("n.v", "n.q", StringComparison.Ordinal));
        await old.ExecuteAsync(edge ? "MATCH ()-[r:R]->() SET r.v=vector([-1,0]),r.q=vector([1,0])" : "MATCH (r:N) SET r.v=vector([-1,0]),r.q=vector([1,0])");
        (await RowsAsync(old, query)).Single()[1].ShouldBe(0d);
        (await RowsAsync(current, query)).Single()[1].ShouldBe(0.5d);
        await old.ExecuteAsync("COMMIT");
        (await RowsAsync(current, query)).Single()[1].ShouldBe(1d);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A failed vector mutation restores the element and the graph")]
    [InlineData("vector-delete")] [InlineData("vector-insert")]
    public async Task Execute_InterruptedReplacement_ShouldRestoreReferences(string boundary)
    {
        await using var engine = GraphDatabaseEngine.Create("atomic", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync(ddl);
        await session.ExecuteAsync("INSERT (:N {k:1,v:vector([1,0])})");
        bool reached = false;
        db.Store.AfterTextIndexMutation = stage =>
        {
            if (stage == boundary) { reached = true; throw new InvalidOperationException("Vector write interrupted"); }
        };
        try
        {
            await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync("MATCH (n:N) SET n.v=vector([0,1])"));
        }
        finally { db.Store.AfterTextIndexMutation = null; }
        reached.ShouldBeTrue();
        (await RowsAsync(session, search)).Single()[1].ShouldBe(1d);
        await session.ExecuteAsync("MATCH (n:N) SET n.v=vector([-1,0])");
        (await RowsAsync(session, search)).Single()[1].ShouldBe(0d);
    }

    private static async Task Refuse(GraphDatabaseSession session, string text, string code)
    {
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(text));
        error.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == code, error.Message);
    }
}
