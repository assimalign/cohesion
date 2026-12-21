using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlTableReclamationTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - DROP INDEX keeps retirement atomic and recovers every write through the last page release (#1508)")]
    [InlineData("statement")]
    [InlineData("schema")]
    [InlineData("script")]
    public async Task Reopen_IndexDrop_ShouldReclaimExactlyOnceAtEveryWrite(string source)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        const int rows = 192;
        const string create = "CREATE INDEX ix ON t(Payload)";
        const string drop = "DROP INDEX ix ON t";
        var storage = new CrashCaptureSqlStorageStrategy();
        SqlDatabaseEngineBuilder Declare(bool dropping)
        {
            var builder = Builder(storage);
            builder.AddDatabase("db", declaration =>
            {
                if (source == "schema")
                {
                    declaration.Schema(schema =>
                    {
                        schema.AllowDestructiveChanges();
                        schema.Table<Item>("t", table =>
                        {
                            table.Key(row => row.Id);
                            table.Column(row => row.Payload, "VARCHAR(1000)");
                            if (!dropping) { table.Index(row => row.Payload); }
                        });
                    });
                }
                else
                {
                    declaration.Script("table", "CREATE TABLE t (Id INT NOT NULL, Payload VARCHAR(1000), CONSTRAINT PK_t PRIMARY KEY (Id))");
                }
                if (source == "script")
                {
                    declaration.Script("create", create);
                    if (dropping) { declaration.Script("drop", drop); }
                }
            });
            return builder;
        }

        BTreeIndexRegistration kept, lost;
        ulong owner, survivor;
        PageId[] heapPages, keptPages, treePages;
        await using (var seed = await Declare(dropping: false).BuildAsync(token))
        {
            var database = await seed.OpenDatabaseAsync("db", token);
            await using var session = await database.CreateSessionAsync(token);
            string payload = new('x', 980);
            await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(1, rows)
                .Select(i => $"({i},'{payload}')")), cancellationToken: token);
            if (source == "statement") { await session.ExecuteAsync(create, cancellationToken: token); }
            kept = database.Catalog.GetIndexRegistrations().Single(index => index.Definition.IsUnique);
            lost = database.Catalog.GetIndexRegistrations().Single(index => !index.Definition.IsUnique);
            owner = database.IndexManager.PageOwner(lost);
            survivor = database.IndexManager.PageOwner(kept);
            heapPages = database.DataStorage.GetOwnerPages(kept.ObjectId).ToArray();
            keptPages = database.DataStorage.GetOwnerIndexPages(survivor).ToArray();
            treePages = database.DataStorage.GetOwnerIndexPages(owner).ToArray();
            treePages.Length.ShouldBeGreaterThan(32);
            database.Coordinator.Checkpoint(token);
            database.CatalogStorage.Checkpoint();
            storage = storage.CaptureDurableImages();
        }

        // Act. Keep the worker behind the catalog commit, then record every write through intent deletion.
        var commits = new List<(int Point, ulong Owner, int Pages)>();
        using var release = new ManualResetEventSlim();
        var builder = source == "statement" ? Builder(storage) : Declare(dropping: true);
        PauseReclamation(builder, release);
        using var recorder = storage.RecordCrashPoints();
        int unpublished;
        await using (var engine = await builder.BuildAsync(token))
        {
            var database = await engine.OpenDatabaseAsync("db", token);
            if (source == "statement")
            {
                await using var session = await database.CreateSessionAsync(token);
                await session.ExecuteAsync(drop, cancellationToken: token);
            }
            unpublished = recorder.Count - 1;
            database.Catalog.GetIndexRegistrations().ShouldBe([kept]);
            database.Catalog.GetPendingTableReclamations().ShouldBe([owner]);
            database.DataStorage.GetOwnerIndexPages(owner).ShouldBe(treePages);
            // Force uncommitted frees to the data file so recovery must also undo stolen pages.
            database.TableReclamation.BeforeBatchCommit = (_, _) => database.DataStorage.WriteBackDirtyPages(int.MaxValue);
            database.TableReclamation.AfterBatch = (id, count) => commits.Add((recorder.Count - 1, id, count));
            release.Set();
            await ReclamationWait.WaitDoneAsync(database, [owner], token);
            recorder.Dispose();
            engine.Workers.OfType<SqlVersionPurgeWorker>().Single().FailureCount.ShouldBe(0);
        }

        // Assert
        commits.ShouldAllBe(commit => commit.Owner == owner && commit.Pages >= 0 && commit.Pages <= 32);
        commits.Sum(commit => commit.Pages).ShouldBe(treePages.Length);
        var releases = commits.Where(commit => commit.Pages > 0).ToArray();
        releases.Length.ShouldBeGreaterThanOrEqualTo(2);
        releases[0].Point.ShouldBeGreaterThan(unpublished);
        releases[^1].Point.ShouldBeGreaterThan(releases[0].Point);
        recorder.Count.ShouldBeGreaterThan(releases[^1].Point + 1);
        _output.WriteLine($"{source} drop at {unpublished}, page commits at {string.Join(", ", releases.Select(item => item.Point))}, {recorder.Count} images");
        for (int point = 0; point < recorder.Count; point++)
        {
            using var resume = new ManualResetEventSlim();
            var recovering = Builder(recorder.Open(point));
            PauseReclamation(recovering, resume);
            await using var engine = await recovering.BuildAsync(token);
            var database = await engine.OpenDatabaseAsync("db", token);
            var catalog = database.Catalog;
            bool live = catalog.TryGetIndex(lost.ObjectId, lost.Definition.Name, out _);
            if (point == 0) { live.ShouldBeTrue(); }
            if (point >= unpublished) { live.ShouldBeFalse(); }
            if (source == "script")
            {
                int completed = catalog.Scripts.SingleOrDefault(script => script.Name == "drop")?.CompletedStatements ?? 0;
                completed.ShouldBe(live ? 0 : 1);
            }
            database.IndexManager.TryGetIndex(lost.ObjectId, lost.Definition.Name, out _).ShouldBe(live);
            var pending = catalog.GetPendingTableReclamations();
            if (live || point == recorder.Count - 1) { pending.ShouldBeEmpty(); }
            else if (point <= releases[^1].Point || pending.Count != 0) { pending.ShouldBe([owner]); }

            int freed = releases.Where(commit => commit.Point <= point).Sum(commit => commit.Pages);
            database.DataStorage.GetOwnerIndexPages(owner).ShouldBe(treePages.Skip(freed), $"write {point}");
            resume.Set();
            await ReclamationWait.WaitDoneAsync(database, live ? Array.Empty<ulong>() : [owner], token);
            database.TableReclamation.ReclaimedPages.ShouldBe(live ? 0L : treePages.Length - freed, $"write {point}");
            database.DataStorage.GetOwnerPages(kept.ObjectId).ShouldBe(heapPages);
            database.DataStorage.GetOwnerIndexPages(survivor).ShouldBe(keptPages);
            catalog.GetIndexRegistrations().OrderBy(index => index.RootPageId).ShouldBe(
                (live ? new[] { kept, lost } : new[] { kept }).OrderBy(index => index.RootPageId));
            AssertPageAccounting(database, live ? null : owner);
            foreach (var page in treePages) { database.DataStorage.FreeSpaceMap.IsAllocated(page).ShouldBe(live); }
            await ReclamationWait.ReadSurvivingTreeAsync(database, kept, rows, token);
            if (live) { await ReclamationWait.ReadSurvivingTreeAsync(database, lost, rows, token); }
            engine.Workers.OfType<SqlVersionPurgeWorker>().Single().FailureCount.ShouldBe(0);
        }
    }

    private static void PauseReclamation(SqlDatabaseEngineBuilder builder, ManualResetEventSlim release)
    {
        builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
        builder.Options.CheckpointJournalSize = 0;
        builder.AddWorker(engine =>
        {
            engine.BeforeProvisioning = database => database.TableReclamation.BeforeBatch = (_, token) => release.Wait(token);
            return new RecordingWorker(engine);
        });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Repeated CREATE and DROP INDEX reuse the data file in process and over the wire (#1508)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RepeatedIndexDrop_ShouldBoundDataFileGrowth(bool wire)
    {
        // Arrange
        string path = Path.Combine(Environment.CurrentDirectory, "_out", "index-reuse", Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        try
        {
            await using var engine = SqlDatabaseEngine.Create("index-reuse", new() { RootPath = path });
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var writer = await database.CreateSessionAsync(token);
            await writer.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: token);
            await writer.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(1, 512).Select(i => $"({i})")), cancellationToken: token);
            string file = Path.Combine(path, "db", "sql.dat");
            long firstLength = 0;
            int treePages = 0;

            async Task ExecuteAsync(string sql)
            {
                if (wire) { await ExecuteWireAsync(engine, sql, token); }
                else { await writer.ExecuteAsync(sql, cancellationToken: token); }
            }

            // Act
            for (int cycle = 0; cycle < 20; cycle++)
            {
                await ExecuteAsync("CREATE INDEX ix ON t(id)");
                ulong owner = database.IndexManager.PageOwner(database.Catalog.GetIndexRegistrations().Single());
                int pages = database.DataStorage.GetOwnerIndexPageCount(owner);
                pages.ShouldBeGreaterThan(1);
                await ExecuteAsync("DROP INDEX ix ON t");
                await ReclamationWait.WaitDoneAsync(database, [owner], token);
                database.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty();
                if (cycle == 0)
                {
                    database.Coordinator.Checkpoint(token);
                    treePages = pages;
                    firstLength = new FileInfo(file).Length;
                }
            }

            // Assert
            database.Coordinator.Checkpoint(token);
            long lastLength = new FileInfo(file).Length;
            lastLength.ShouldBeLessThanOrEqualTo(firstLength + (long)treePages * Page.Size);
            (await CountAsync(writer, "t", token)).ShouldBe(512L);
            _output.WriteLine($"First length {firstLength}, last length {lastLength}, tree pages {treePages}");
        }
        finally { if (Directory.Exists(path)) { Directory.Delete(path, recursive: true); } }
    }
}
