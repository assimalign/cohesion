using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlClusteredPostingCatalogTests
{
    private const string main = "CREATE CLUSTERED INDEX main ON t(k)";
    private const string text = "CREATE INDEX words ON t USING FULLTEXT(a)";
    private const string near = "CREATE INDEX near ON t USING SPATIAL(g) WITH (xmin=0,ymin=0,xmax=100,ymax=100)";
    private const string match = "SELECT k FROM t WHERE to_tsvector(a) @@ to_tsquery('cat')";
    private const string box = "SELECT k FROM t WHERE g && ST_MakeEnvelope(1,1,9,9,0)";
    private const string insert = "INSERT INTO t SELECT 301-i,'cat',ST_Point(5,5,0) FROM GENERATE_SERIES(1,300) AS s(i)";

    [Fact(DisplayName = "Cohesion Test [Sql] - One invisible tree follows the first and last posting through each storage replacement")]
    public async Task RewriteAsync_PostingLifetime_ShouldPublishAllOwnersTogether()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var engine = SqlDatabaseEngine.Create("owners", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,a TEXT,g GEOMETRY(POINT,0))");
        await Execute(session, insert);
        await Execute(session, text);
        await Check(1, false);
        await Execute(session, main);
        ulong numbers = await Check(2, true);
        await Execute(session, "CREATE INDEX IF NOT EXISTS words ON t USING FULLTEXT(a)");
        (await Check(2, true)).ShouldBe(numbers);
        await Execute(session, near);
        (await Check(3, true)).ShouldBe(numbers);
        await Refuses(session, "DROP INDEX \"\" ON t", "CS05013");
        await Refuses(session, "CREATE INDEX \"\" ON t(k)", "CS05013");
        await Refuses(session, "ALTER TABLE t DROP COLUMN a", "CS03056");
        await Execute(session, "DROP INDEX words ON t");
        (await Check(2, true)).ShouldBe(numbers);
        await Execute(session, "DROP INDEX near ON t");
        await Check(1, false);
        await Execute(session, $"INSERT INTO t(k,a) VALUES(301,'{new string('q', 1025)}')");
        await Refuses(session, text, "CS05110");
        await Check(1, false);
        await Execute(session, "DELETE FROM t WHERE k=301");
        await Execute(session, text);
        (await Check(2, true)).ShouldNotBe(numbers);
        await Execute(session, "CREATE INDEX words ON t(k) WITH (DROP_EXISTING=ON)");
        await Check(2, false);
        await Execute(session, "DROP INDEX words ON t");
        await Execute(session, text);
        await Execute(session, "DROP INDEX main ON t");
        await Check(1, false);
        await Execute(session, main);
        numbers = await Check(2, true);
        await Execute(session, "CREATE CLUSTERED INDEX main ON t(k DESC) WITH (DROP_EXISTING=ON)");
        (await Check(2, true)).ShouldNotBe(numbers);
        await Execute(session, "ALTER TABLE t ALTER COLUMN k TYPE BIGINT");
        await Check(2, true);
        await Execute(session, "CREATE INDEX normal ON t(k)");
        await Execute(session, "CREATE INDEX normal ON t(k DESC) WITH (DROP_EXISTING=ON)");
        numbers = await Check(3, true);
        await db.RewriteTableAsync("dbo", "t", stop.Token);
        (await Check(3, true)).ShouldNotBe(numbers);
        numbers = await Check(3, true);
        await Execute(session, "TRUNCATE TABLE t");
        (await Check(3, true, 0)).ShouldNotBe(numbers);
        await Execute(session, insert);
        await Check(3, true);
        await Execute(session, "DROP TABLE t");
        await Empty();
        await Execute(session, "CREATE SCHEMA x");
        await Execute(session, "CREATE TABLE x.t(k INT PRIMARY KEY CLUSTERED,a TEXT)");
        await Execute(session, "CREATE INDEX words ON x.t USING FULLTEXT(a)");
        await Execute(session, "DROP SCHEMA x CASCADE");
        await Empty();

        async Task Empty()
        {
            await Account(db, stop.Token);
            db.Catalog.GetIndexRegistrations().ShouldBeEmpty();
        }

        async Task<ulong> Check(int visible, bool required, int rows = 300)
        {
            await Account(db, stop.Token);
            var table = db.Catalog.Tables.Single();
            ulong id = table.ObjectId;
            var indexes = db.Catalog.GetIndexes(id);
            (table.RowNumberIndex is not null).ShouldBe(required);
            db.Catalog.GetIndexRegistrations().Count.ShouldBe(visible + (required ? 1 : 0));
            db.Catalog.TryGetIndex(id, "", out _).ShouldBeFalse();
            db.Catalog.GetPlanningIndexes(id).Count.ShouldBe(visible);
            db.Catalog.CaptureSnapshot().GetIndexes(id).Count.ShouldBe(visible);
            indexes.Count.ShouldBe(visible);
            var names = (await Rows(session, "SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES WHERE TABLE_NAME='t'"))
                .Select(row => (string)row[0]!).Order();
            names.ShouldBe(indexes.Select(index => index.Name).Order());
            foreach (var index in indexes.Where(index => index.Posting is not null))
            {
                string search = index.Spatial is null ? match : box;
                (await Rows(session, search)).Length.ShouldBe(rows);
                session.LastStatementMetrics!.AccessPath.ShouldContain(index.Name);
            }
            return table.RowNumberIndex?.RowNumberOwner ?? 0;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A running search finishes across a rewrite or dropping its last posting")]
    [InlineData(false, "cluster")]
    [InlineData(true, "cluster")]
    [InlineData(false, "uncluster")]
    [InlineData(true, "uncluster")]
    [InlineData(false, "drop")]
    [InlineData(true, "drop")]
    [InlineData(false, "truncate")]
    [InlineData(true, "table")]
    public async Task SelectAsync_RetiredNumbers_ShouldFinishUsingTheOldLookup(bool spatial, string action)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using var engine = SqlDatabaseEngine.Create("retire", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var reader = await db.CreateSessionAsync();
        await using var editor = await db.CreateSessionAsync();
        await Execute(editor, "CREATE TABLE t(k INT,a TEXT,g GEOMETRY(POINT,0))");
        if (action != "cluster") { await Execute(editor, main); }
        await Execute(editor, insert);
        await Execute(editor, spatial ? near : text);
        string sql = spatial ? box : match;
        string change = action switch
        {
            "cluster" => main,
            "uncluster" => "DROP INDEX main ON t",
            "truncate" => "TRUNCATE TABLE t",
            "table" => "DROP TABLE t",
            _ => spatial ? "DROP INDEX near ON t" : "DROP INDEX words ON t",
        };
        var expected = Enumerable.Range(1, 300);
        await using var snapshot = await reader.BeginTransactionAsync(
            IsolationLevel.Snapshot, stop.Token);
        (await Read()).ShouldBe(expected);
        reader.LastStatementMetrics!.AccessPath.ShouldContain(spatial ? "near" : "words");
        var owner = db.Catalog.Tables.Single().RowNumberIndex?.RowNumberOwner;
        int changed = 0;
        SqlPlanExecutor.RowDecoded = values =>
        {
            if (Interlocked.Exchange(ref changed, 1) != 0) { return; }
            editor.ExecuteAsync(change, cancellationToken: stop.Token).AsTask().GetAwaiter().GetResult();
            if (owner.HasValue) { db.Catalog.TryGetRetiredMainTree(owner.Value, out _).ShouldBeTrue(); }
            if (action == "drop")
            {
                editor.ExecuteAsync(spatial ? near : text, cancellationToken: stop.Token).AsTask().GetAwaiter().GetResult();
            }
        };
        try { (await DedicatedTestTask.Run(Read, stop.Token)).ShouldBe(expected); }
        finally { SqlPlanExecutor.RowDecoded = null; }
        changed.ShouldBe(1);
        if (action != "table") { (await Read()).ShouldBe(expected); }
        await snapshot.CommitAsync(stop.Token);
        await Account(db, stop.Token);
        if (owner.HasValue) { db.Catalog.TryGetRetiredMainTree(owner.Value, out _).ShouldBeFalse(); }
        if (action == "truncate") { (await Read()).ShouldBeEmpty(); }
        else if (action != "table")
        {
            (await Read()).ShouldBe(expected);
            reader.LastStatementMetrics!.AccessPath.ShouldContain(spatial ? "near" : "words");
            (db.Catalog.Tables.Single().RowNumberIndex is not null).ShouldBe(action != "uncluster");
        }

        async Task<int[]> Read() => (await Rows(reader, sql)).Select(row => (int)row[0]!).Order().ToArray();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Crash and cancellation see both roots or neither at each build and drop boundary")]
    [InlineData("owner-reserved", 1)]
    [InlineData("owner-reserved", 2)]
    [InlineData("root-before-commit", 1)]
    [InlineData("root-before-commit", 2)]
    [InlineData("root-committed", 1)]
    [InlineData("root-committed", 2)]
    [InlineData("chunk-start", 1)]
    [InlineData("chunk-before-commit", 1)]
    [InlineData("chunk-committed", 1)]
    [InlineData("chunk-start", 2)]
    [InlineData("chunk-committed", 2)]
    [InlineData("posting-installed", 2)]
    [InlineData("publication-before", 2)]
    [InlineData("publication-after", 2)]
    [InlineData("drop-before", 0)]
    [InlineData("drop-after", 0)]
    public async Task PublishAsync_Interrupted_ShouldRecoverTheSamePair(string point, int tree)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("interrupt", new() { StorageStrategy = storage });
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,a TEXT,g GEOMETRY(POINT,0))");
        await Execute(session, main);
        await Execute(session, insert);
        if (tree == 0) { await Execute(session, text); }
        string sql = tree == 0 ? "DROP INDEX words ON t" : text;
        bool committed = point.EndsWith("-after", StringComparison.Ordinal);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        CrashCaptureSqlStorageStrategy? image = null;
        int reserved = 0;
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            if (stage == "owner-reserved") { reserved++; }
            if (stage != point || reserved != tree || image is not null) { return; }
            image = storage.CaptureDurableImages();
            cancel.Cancel();
        };
        try
        {
            if (committed) { await session.ExecuteAsync(sql, cancellationToken: cancel.Token); }
            else
            {
                await Should.ThrowAsync<OperationCanceledException>(async () =>
                    await session.ExecuteAsync(sql, cancellationToken: cancel.Token));
            }
        }
        finally { SqlPlanExecutor.IndexBuildBoundary = null; }
        image.ShouldNotBeNull();
        await Check(db, session);
        await using var reopened = SqlDatabaseEngine.Create("recovered", new() { StorageStrategy = image });
        var recovered = await reopened.OpenDatabaseAsync("db", stop.Token);
        await using var reader = await recovered.CreateSessionAsync(stop.Token);
        await Check(recovered, reader);

        async Task Check(SqlDatabase database, SqlDatabaseSession connection)
        {
            await Account(database, stop.Token);
            var table = database.Catalog.Tables.Single();
            bool present = committed == (tree != 0);
            (table.RowNumberIndex is not null).ShouldBe(present);
            database.Catalog.TryGetIndex(table.ObjectId, "words", out _).ShouldBe(present);
            database.Catalog.GetIndexRegistrations().Count.ShouldBe(present ? 3 : 1);
            (await Rows(connection, match)).Length.ShouldBe(300);
            if (!committed)
            {
                await Execute(connection, sql);
                await Account(database, stop.Token);
                var retried = database.Catalog.Tables.Single();
                (retried.RowNumberIndex is not null).ShouldBe(tree != 0);
                database.Catalog.TryGetIndex(retried.ObjectId, "words", out _).ShouldBe(tree != 0);
                (await Rows(connection, match)).Length.ShouldBe(300);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A visible posting with either lookup missing reports corruption")]
    [InlineData("")]
    [InlineData("main")]
    public async Task SelectAsync_MissingEntry_ShouldReportCorruption(string name)
    {
        await using var engine = SqlDatabaseEngine.Create("damage", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,a TEXT)");
        await Execute(session, main);
        await Execute(session, text);
        await Execute(session, "INSERT INTO t VALUES(2,'cat')");
        var table = db.Catalog.Tables.Single();
        db.IndexManager.TryGetIndex(table.ObjectId, name, out var tree).ShouldBeTrue();
        await using (var cursor = tree.OpenVersionCursor(IndexKeyRange.All))
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            using var bracket = db.DataStorage.BeginTransaction();
            await tree.EraseAsync(bracket, cursor.CurrentKey, cursor.CurrentEntryReference, cursor.CurrentVersion);
            bracket.Commit();
        }
        await Should.ThrowAsync<DatabaseCorruptionException>(() => Rows(session, match));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A catalog with an inconsistent row number directory cannot open")]
    [InlineData("")]
    [InlineData("words")]
    [InlineData("main")]
    public async Task OpenAsync_InconsistentDirectory_ShouldRejectEveryOrphan(string removed)
    {
        await using var engine = SqlDatabaseEngine.Create("orphans", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,a TEXT)");
        await Execute(session, main);
        await Execute(session, text);
        // Remove just one description and its registration, bypassing SQL's paired publication.
        await db.Catalog.DropIndexAsync(db.Catalog.Tables.Single().ObjectId, removed, []);
        Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(db)).Diagnostics.Single().Code.ShouldBe("CS06059");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Schema migration and script verification see only named indexes")]
    public async Task BuildAsync_DeclaredPosting_ShouldKeepReceiptsAndPlansPublic()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        ulong owner = 0;
        for (int pass = 0; pass < 3; pass++)
        {
            var desired = SqlSchema.Create("app", schema => schema.Schema(ns => ns.Table("t", table =>
            {
                table.Column("k").IntType().NotNull();
                table.Column("a").TextType();
                if (pass != 0) { table.Column("extra").IntType(); }
            })));
            var builder = SqlDatabaseEngine.CreateBuilder("scripts");
            builder.Options.StorageStrategy = storage;
            builder.AddDatabase("app", database =>
            {
                database.Schema(desired);
                database.Script("indexes", main + "; " + text + ";");
                if (pass == 2) { database.Provisioning = SqlProvisioningMode.Verify; }
            });
            await using (var engine = await builder.BuildAsync())
            {
                var db = await engine.OpenDatabaseAsync("app");
                await using var session = await db.CreateSessionAsync();
                var table = db.Catalog.Tables.Single(t => t.Name == "t");
                (table.FindColumn("extra") is not null).ShouldBe(pass != 0);
                if (pass == 0)
                {
                    owner = table.RowNumberIndex!.RowNumberOwner;
                    await Execute(session, "INSERT INTO t(k,a) VALUES(1,'cat')");
                }
                table.RowNumberIndex!.RowNumberOwner.ShouldBe(owner);
                var receipt = db.Catalog.Scripts.Single(script => script.Name == "indexes");
                receipt.CompletedStatements.ShouldBe(2);
                receipt.StatementObjects.ShouldBe(new[] { "main", "words" }.Select(name => SqlObjectIdentity.Index("dbo", "t", name)));
                receipt.Objects.Count.ShouldBe(2);
                var plan = await Rows(session, "EXPLAIN " + match);
                plan.Where(row => row[4] is not null).Single()[4].ShouldBe("words");
                (await Rows(session, match)).Single()[0].ShouldBe(1);
                await Refuses(session, "DROP INDEX words ON t", "CS03066");
            }
            storage = storage.CaptureDurableImages();
        }
    }

    private static async Task Account(SqlDatabase database, CancellationToken token)
    {
        await ReclamationWait.WaitDoneAsync(database, database.Catalog.GetPendingTableReclamations(), token);
        SqlTableReclamationTests.AssertPageAccounting(database);
    }
}
