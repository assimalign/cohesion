using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Indexing;

using static Assimalign.Cohesion.Database.Documents.Tests.DocumentVectorTests;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentPlanarRecoveryTests
{
    private const string create = DocumentPlanarOracle.Create;
    private const string query = "SELECT META(d).id FROM items d ORDER BY PLANAR_DISTANCE(d.p,[0,0]) LIMIT 2";

    [Fact(DisplayName = "Cohesion Test [Documents] - Recovery at each planar write boundary agrees with the visible documents")]
    public async Task Open_CutDuringPlanarWrites_ShouldAgreeWithDocuments()
    {
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = DocumentDatabaseEngine.Create("recovery", new()
        {
            StorageStrategy = strategy,
            Durability = StorageCommitDurability.Synchronous,
            MaintenanceInterval = TimeSpan.FromHours(1),
            CheckpointInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1)
        });
        var database = await engine.CreateDatabaseAsync("source");
        await using var writer = await database.CreateSessionAsync();
        await writer.CreateCollectionAsync("items");
        await writer.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{p:[1,0]}),('b',{p:[2,0]}),('c',{p:[3,0]})");
        database.Coordinator.Checkpoint(CancellationToken.None);
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage == "build-chunk") { Capture("unpublished"); }
        };
        try { await writer.ExecuteAsync(create); }
        finally { database.Catalog.AfterIndexRetirementMutation = null; }
        database.Coordinator.Checkpoint(CancellationToken.None);
        int count = 0;
        await using var transaction = await writer.BeginTransactionAsync();
        database.Catalog.AfterIndexPostingApplied = _ => Capture("step" + ++count);
        try
        {
            await writer.ExecuteAsync("UPDATE items SET p=[9,0] WHERE META().id='a'");
            await writer.ExecuteAsync("UPDATE items SET p=null WHERE META().id='b'");
        }
        finally { database.Catalog.AfterIndexPostingApplied = null; }
        count.ShouldBe(4);
        Capture("uncommitted");
        await transaction.CommitAsync();
        Capture("committed");

        await using (var abandoned = await engine.OpenDatabaseAsync("unpublished"))
        {
            for (int i = 0; i < 8; i++) { abandoned.Coordinator.RunVersionPurgePass(CancellationToken.None); }
            abandoned.DataStorage.GetIndexOwners(0).ShouldBeEmpty();
        }
        foreach (string image in new[] { "step1", "step2", "step3", "step4", "uncommitted", "committed" })
        {
            await using var opened = await engine.OpenDatabaseAsync(image);
            await using var reader = await opened.CreateSessionAsync();
            string[] expected = image == "committed" ? ["b", "c"] : ["a", "b"];
            (await IdsAsync(reader, query)).ShouldBe(expected, image);
            reader.LastQueryIndexEntriesRead.ShouldBeGreaterThan(0);
            await using var check = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
            var snapshot = check.Context.Snapshot;
            var items = opened.Catalog.FindCollection("items", snapshot)!.Value;
            var index = opened.Catalog.GetIndexes(items.Id, snapshot).Single();
            await using (var cursor = opened.Catalog.ResolveIndex(index).OpenCursor(snapshot, IndexKeyRange.All))
            {
                int postings = 0;
                while (await cursor.MoveNextAsync(CancellationToken.None))
                {
                    opened.Catalog.PostingDocument(items.Id, cursor.CurrentEntryReference, snapshot).ShouldNotBeNull();
                    postings++;
                }
                postings.ShouldBe(3, image);
            }
            await check.RollbackAsync();
            await reader.ExecuteAsync("DROP INDEX points ON items");
            (await IdsAsync(reader, query)).ShouldBe(expected, image);
        }

        void Capture(string image)
        {
            database.DataStorage.WriteBackDirtyPages(int.MaxValue);
            database.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
            strategy.CopyDatabase("source", image);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Bounded builds and maintenance refuse before a planar mutation when the grant is too small")]
    public async Task Execute_TightStatementBudget_ShouldRefuseWithoutPublishing()
    {
        await using var engine = DocumentDatabaseEngine.Create("budget", new() { StatementMemoryBudget = 256 * 1024 });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        string padding = new('a', 300_000);
        string large = "{\"p\":[1,0],\"pad\":\"" + padding + "\"}";
        await items.PutAsync(session, "a", Encoding.UTF8.GetBytes(large));

        await DocumentSearchTests.RefuseAsync(session, create, "CD05018");
        (await DocumentSubqueryTests.RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
        await items.PutAsync(session, "a", """{"p":[2,0]}"""u8.ToArray());
        await session.ExecuteAsync(create);
        int changes = 0;
        database.Catalog.AfterIndexPostingApplied = _ => changes++;
        try
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await items.PutAsync(session, "a", Encoding.UTF8.GetBytes(large)));
            failure.Diagnostics.First().Code.ShouldBe("CD05018");
        }
        finally { database.Catalog.AfterIndexPostingApplied = null; }
        changes.ShouldBe(0);
        // The search for the nearest has no room, and the documents are read and sorted.
        (await DocumentSubqueryTests.RowsAsync(session, query.Replace("LIMIT 2", "LIMIT 4096"))).Single().GetString(0).ShouldBe("a");
        var rows = await DocumentSubqueryTests.RowsAsync(session, "SELECT PLANAR_DISTANCE(p,[0,0]) AS dist FROM items");
        rows.Single().GetValue(0).ShouldBe(2m);
        database.IsOffline.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Cancelling between a cell tombstone and a NULL posting restores the old version")]
    public async Task Write_CancelAfterTombstone_ShouldRestorePoint()
    {
        await using var engine = DocumentDatabaseEngine.Create("cancel-write", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        await session.ExecuteAsync(create);
        await items.PutAsync(session, "a", """{"p":[1,0]}"""u8.ToArray());
        using var stop = new CancellationTokenSource();
        database.Catalog.AfterIndexPostingApplied = count => { if (count == 1) { stop.Cancel(); } };
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await items.PutAsync(session, "a", """{"p":null}"""u8.ToArray(), cancellationToken: stop.Token));
        }
        finally { database.Catalog.AfterIndexPostingApplied = null; }
        (await IdsAsync(session, "SELECT META().id FROM items WHERE PLANAR_WITHIN_CIRCLE(p,[1,0],0)")).ShouldBe(["a"]);
        session.LastQueryIndexEntriesRead.ShouldBe(1);
        (await IdsAsync(session, query)).ShouldBe(["a"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - A cancelled planar backfill releases its pages and buffers one key per document")]
    public async Task Create_CancelAfterFirstChunk_ShouldReclaimPages()
    {
        await using var engine = DocumentDatabaseEngine.Create("cancel", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        for (int i = 0; i < 130; i++) { await items.PutAsync(session, i.ToString(), """{"p":[1,2]}"""u8.ToArray()); }
        using var stop = new CancellationTokenSource();
        int buffered = 0;
        database.Catalog.IndexBuildPostingsBuffered = count => buffered = Math.Max(buffered, count);
        database.Catalog.AfterIndexRetirementMutation = stage => { if (stage == "build-chunk") { stop.Cancel(); } };
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await session.ExecuteAsync(create, cancellationToken: stop.Token));
        }
        finally
        {
            database.Catalog.AfterIndexRetirementMutation = null;
            database.Catalog.IndexBuildPostingsBuffered = null;
        }
        buffered.ShouldBe(1);
        for (int i = 0; i < 8; i++) { database.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        database.DataStorage.GetIndexOwners(0).ShouldBeEmpty();
        await session.ExecuteAsync(create);
    }
}
