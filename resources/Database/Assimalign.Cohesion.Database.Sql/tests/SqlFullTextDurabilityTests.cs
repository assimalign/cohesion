using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlFullTextDurabilityTests
{
    private const string ddl = "CREATE INDEX words ON t USING FULLTEXT(body)";
    private const string search = "SELECT id FROM t WHERE to_tsvector(body) @@ to_tsquery('cat') ORDER BY id";

    [Theory(DisplayName = "Cohesion Test [Sql] - Full-text build and maintenance recover at every storage write")]
    [InlineData("build")]
    [InlineData("UPDATE t SET body='dog'")]
    [InlineData("DELETE FROM t")]
    [InlineData("INSERT INTO t VALUES (2,'cat')")]
    public async Task OpenDatabaseAsync_InterruptedWrites_ShouldRecoverWholeIndex(string operation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy();
        CrashCaptureSqlStorageStrategy.CrashPointRecorder cuts;
        bool build = operation == "build";
        await using (var engine = SqlDatabaseEngine.Create("search", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var session = await database.CreateSessionAsync(token);
            await ExecuteAsync(session, "CREATE TABLE t(id INT,body TEXT)");
            await ExecuteAsync(session, "INSERT INTO t VALUES(1,'cat')");
            if (!build) { await ExecuteAsync(session, ddl); }
            database.CheckpointDataStorage(token);
            using (cuts = storage.RecordCrashPoints())
            {
                await ExecuteAsync(session, build ? ddl : operation);
                database.CheckpointDataStorage(token);
            }
        }

        var states = new HashSet<int>();
        for (int i = 0; i < cuts.Count; i++)
        {
            await using var engine = SqlDatabaseEngine.Create("recover", new() { StorageStrategy = cuts.Open(i) });
            var database = await engine.OpenDatabaseAsync("db", token);
            await using var session = await database.CreateSessionAsync(token);
            var table = database.Catalog.Tables.Single();
            bool published = database.Catalog.TryGetIndex(table.ObjectId, "words", out _);
            database.IndexManager.TryGetPosting(table.ObjectId, "words", out var posting).ShouldBe(published);
            var rows = await RowsAsync(session, search);
            if (published)
            {
                session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
                await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, token);
                await using var cursor = posting.OpenCursor(transaction.Context.Snapshot, PostingTerm.EncodeKey("cat"));
                int count = 0;
                while (await cursor.MoveNextAsync(token)) { count++; }
                count.ShouldBe(rows.Count);
            }
            else { build.ShouldBeTrue(); }
            var scan = await RowsAsync(session, search.Replace("body)", "body || '')"));
            rows.Select(row => row[0]).ShouldBe(scan.Select(row => row[0]));
            states.Add(published ? rows.Count : -1);
        }
        states.Order().ShouldBe(build ? [-1, 1] : operation.StartsWith("INSERT", StringComparison.Ordinal) ? [1, 2] : [0, 1]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Full-text build brackets expose only complete catalog publications")]
    [InlineData("owner-reserved")]
    [InlineData("root-before-commit")]
    [InlineData("root-committed")]
    [InlineData("chunk-start")]
    [InlineData("chunk-committed")]
    [InlineData("posting-installed")]
    [InlineData("publication-before")]
    [InlineData("publication-after")]
    public async Task OpenDatabaseAsync_BuildBoundaries_ShouldReclaimUnpublishedOwners(string stage)
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("brackets", new() { StorageStrategy = storage });
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var writer = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(writer, "CREATE TABLE t(id INT,body TEXT)");
        await ExecuteAsync(writer, "INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(1, 140).Select(i => $"({i},'cats run')")));
        CrashCaptureSqlStorageStrategy? image = null;
        ulong owner = 0;
        SqlPlanExecutor.IndexBuildBoundary = (boundary, _, _) =>
        {
            if (stage != boundary || image is not null) { return; }
            owner = boundary == "owner-reserved" ? db.Catalog.CaptureTableReclamations().Single().ObjectId :
                db.IndexManager.PageOwner(db.IndexManager.ExportRegistrations().Single());
            db.DataStorage.WriteBackDirtyPages(int.MaxValue);
            db.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
            image = storage.CaptureDurableImages();
        };
        try { await ExecuteAsync(writer, ddl); }
        finally { SqlPlanExecutor.IndexBuildBoundary = null; }

        await using var reopened = SqlDatabaseEngine.Create("brackets", new() { StorageStrategy = image.ShouldNotBeNull() });
        var recovered = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        bool published = stage == "publication-after";
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await ReclamationWait.WaitDoneAsync(recovered, published ? [] : [owner], guard.Token);
        (recovered.DataStorage.GetOwnerIndexPageCount(owner) > 0).ShouldBe(published);
        await using var reader = await recovered.CreateSessionAsync(CancellationToken.None);
        (await RowsAsync(reader, search)).Count.ShouldBe(140);
        reader.LastStatementMetrics!.AccessPath.ShouldBe(published ? "fulltext:words" : "scan");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DROP releases posting roots, dictionary pages and promoted lists")]
    [InlineData("DROP INDEX words ON t")]
    [InlineData("DROP TABLE t")]
    public async Task ExecuteAsync_DropOwner_ShouldReclaimEveryPage(string drop)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("pages", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT,body TEXT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(1, 160).Select(i => $"({i},'cat cat dog')")));
        await ExecuteAsync(session, ddl);
        var registration = database.Catalog.GetIndexRegistrations().Single();
        registration.Definition.Kind.ShouldBe(IndexKind.Posting);
        ulong owner = database.IndexManager.PageOwner(registration);
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBeGreaterThan(2);
        await ExecuteAsync(session, drop);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await ReclamationWait.WaitDoneAsync(database, drop == "DROP TABLE t" ? [registration.ObjectId, owner] : [owner], guard.Token);
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A stored analyzer version mismatch refuses open without file changes")]
    public async Task OpenDatabaseAsync_UnknownAnalyzerVersion_ShouldPreserveBothFileSets()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("version", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var writer = await db.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(writer, "CREATE TABLE t(id INT,body TEXT)");
            await ExecuteAsync(writer, ddl);
        }
        var changed = storage.CaptureDurableImages();
        using (var catalog = changed.OpenStorage("db", catalog: true))
        {
            using var scan = catalog.GetUnitIterator();
            bool found = false;
            while (scan.MoveNext())
            {
                var unit = scan.Current;
                var reader = new DatabaseKeyReader(unit.Data.Span);
                if (reader.ReadInt32() != 5) { continue; }
                var bytes = unit.Data.ToArray();
                var suffix = new DatabaseKeyWriter().AppendInt32(1).AppendBoolean(false).ToArray();
                bytes.AsSpan().EndsWith(suffix).ShouldBeTrue();
                new DatabaseKeyWriter().AppendInt32(999).AppendBoolean(false).ToArray().CopyTo(bytes, bytes.Length - suffix.Length);
                using var tx = catalog.BeginTransaction();
                catalog.UpdateRow(tx, unit.PageId, unit.SlotIndex, bytes);
                tx.Commit();
                found = true;
                break;
            }
            found.ShouldBeTrue();
        }
        var image = changed.CaptureDurableImages();
        await using var probe = SqlDatabaseEngine.Create("probe", new() { StorageStrategy = image });
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await probe.OpenDatabaseAsync("db", CancellationToken.None));
        failure.Diagnostics.ShouldContain(d => d.Code == "CS06062");
        foreach (bool catalog in new[] { true, false })
        {
            var before = changed.GetDurableImage("db", catalog);
            var after = image.GetDurableImage("db", catalog);
            after.Data.ShouldBe(before.Data);
            after.Journal.ShouldBe(before.Journal);
            after.Backup.ShouldBe(before.Backup);
        }
    }
}
