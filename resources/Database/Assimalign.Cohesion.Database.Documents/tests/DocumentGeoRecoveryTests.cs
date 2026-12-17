using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

using static Assimalign.Cohesion.Database.Documents.Tests.DocumentGeoOracle;
using static Assimalign.Cohesion.Database.Documents.Tests.DocumentVectorTests;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentGeoRecoveryTests
{
    private const string near = "SELECT META().id FROM items ORDER BY GEO_DISTANCE(p,{type:'Point',coordinates:[180,11]}) LIMIT 2";
    private const string atPole = "GEO_WITHIN(p,{type:'Polygon',coordinates:[[[-135,80],[-45,80],[45,80],[135,80],[-135,80]]]})";

    private static byte[] Content(string shape) => Encoding.UTF8.GetBytes("{\"p\":" + shape + "}");

    // Inspect the actual visible keys, including orphaned postings an exact
    // residual or failed catalog lookup would otherwise hide.
    private static async Task<(string Id, ulong Cell)[]> PostingsAsync(DocumentDatabase database, TransactionSnapshot snapshot)
    {
        var collection = database.Catalog.FindCollection("items", snapshot)!.Value;
        var index = database.Catalog.GetIndexes(collection.Id, snapshot).Single();
        index.IsGeo.ShouldBeTrue();
        var keys = new List<(string Id, ulong Cell)>();
        await using var cursor = database.Catalog.ResolveIndex(index).OpenCursor(snapshot, IndexKeyRange.All);
        while (await cursor.MoveNextAsync(CancellationToken.None))
        {
            var entry = database.Catalog.PostingDocument(collection.Id, cursor.CurrentEntryReference, snapshot);
            cursor.CurrentKey.Encoded.Length.ShouldBe(8);
            keys.Add((entry.ShouldNotBeNull().Id, BinaryPrimitives.ReadUInt64BigEndian(cursor.CurrentKey.Encoded.Span)));
        }
        return keys.OrderBy(key => key.Id, StringComparer.Ordinal).ThenBy(key => key.Cell).ToArray();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - V7 GEO pins the stored cell IDs independently of the covering implementation")]
    public async Task Create_FixedGeographies_ShouldStoreGoldenCells()
    {
        await using var engine = DocumentDatabaseEngine.Create("keys", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        await items.PutAsync(session, "point", Content(Point));
        await items.PutAsync(session, "line", Content(Line));
        await items.PutAsync(session, "pole", Content(North));
        await items.PutAsync(session, "multi", Content(Multi));
        await items.PutAsync(session, "invalid", Content("""{"type":"Point","coordinates":[200,0]}"""));
        await items.PutAsync(session, "empty", Content(Empty));
        await items.PutAsync(session, "missing", "{}"u8.ToArray());
        await items.PutAsync(session, "null", Content("null"));

        await session.ExecuteAsync(Create);
        await using var pin = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
        var keys = await PostingsAsync(database, pin.Context.Snapshot);

        keys.Length.ShouldBe(49);
        ulong[] Cells(string id) => keys.Where(k => k.Id == id).Select(k => k.Cell).ToArray();
        Cells("point").ShouldBe([0x119B48BBDFC1A915UL]);
        Cells("line").ShouldBe(
        [
            0x652C500000000000UL, 0x652C610000000000UL, 0x652C900000000000UL, 0x652CB00000000000UL,
            0x652CD00000000000UL, 0x652CF00000000000UL, 0x652D400000000000UL, 0x652DC00000000000UL,
            0x6532400000000000UL, 0x6532C00000000000UL, 0x7ACD400000000000UL, 0x7ACDC00000000000UL,
            0x7AD2400000000000UL, 0x7AD2C00000000000UL, 0x7AD3400000000000UL, 0x7AD3C00000000000UL,
        ]);
        Cells("pole").ShouldBe(
        [
            0x4544000000000000UL, 0x454C000000000000UL, 0x4554000000000000UL, 0x455C000000000000UL,
            0x4FE4000000000000UL, 0x4FEC000000000000UL, 0x4FF4000000000000UL, 0x4FFC000000000000UL,
            0x5004000000000000UL, 0x500C000000000000UL, 0x5014000000000000UL, 0x501C000000000000UL,
            0x5AA4000000000000UL, 0x5AAC000000000000UL, 0x5AB4000000000000UL, 0x5ABC000000000000UL,
        ]);
        Cells("multi").ShouldBe(
        [
            0x1001400000000000UL, 0x1003000000000000UL, 0x1005000000000000UL, 0x1007000000000000UL,
            0x1008C00000000000UL, 0x100F000000000000UL, 0x1010100000000000UL, 0x101B000000000000UL,
            0x101CC00000000000UL, 0x178C000000000000UL, 0x1794000000000000UL, 0x17E4000000000000UL,
            0x17EC000000000000UL, 0x17F4000000000000UL, 0x17F9000000000000UL, 0x17FB000000000000UL,
        ]);
        await pin.RollbackAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Updating and deleting multi-cell versions preserves old snapshots, savepoints and rollback")]
    public async Task Write_FewerCells_ShouldRemoveEveryOldPosting()
    {
        await using var engine = DocumentDatabaseEngine.Create("versions", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        var items = await writer.CreateCollectionAsync("items");
        await writer.ExecuteAsync(Create);
        await items.PutAsync(writer, "a", Content(Line));
        await items.PutAsync(writer, "b", Content(North));
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        var before = await PostingsAsync(database, pin.Context.Snapshot);
        before.Count(key => key.Id == "a").ShouldBeGreaterThan(1);
        before.Count(key => key.Id == "b").ShouldBeGreaterThan(1);

        for (int pass = 0; pass < 2; pass++)
        {
            await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.Snapshot);
            await writer.ExecuteAsync("SAVEPOINT keep");
            await ChangeAsync();
            await writer.ExecuteAsync("ROLLBACK TO SAVEPOINT keep");
            (await PostingsAsync(database, transaction.Context.Snapshot)).ShouldBe(before);
            await ChangeAsync();
            if (pass == 0) { await transaction.RollbackAsync(); }
            else { await transaction.CommitAsync(); }
            database.Coordinator.RunVersionPurgePass(CancellationToken.None);
            (await PostingsAsync(database, pin.Context.Snapshot)).ShouldBe(before);
            (await IdsAsync(reader, near)).ShouldBe(["a", "b"]);
            (await IdsAsync(reader, "SELECT META().id FROM items WHERE " + atPole)).ShouldBe(["b"]);
            (await IdsAsync(writer, near)).ShouldBe(pass == 0 ? ["a", "b"] : ["a"]);
        }
        await pin.CommitAsync();
        (await items.DeleteAsync(writer, "a")).ShouldBeTrue();
        await using var check = await writer.BeginTransactionAsync(IsolationLevel.Snapshot);
        (await PostingsAsync(database, check.Context.Snapshot)).ShouldBeEmpty();
        await check.RollbackAsync();

        async Task ChangeAsync()
        {
            await writer.ExecuteAsync("UPDATE items SET p={type:'Point',coordinates:[12,23]} WHERE GEO_INTERSECTS(p," +
                "{type:'LineString',coordinates:[[179,10],[-179,12]]})");
            writer.LastQueryIndexEntriesRead.ShouldBeGreaterThan(0);
            await writer.ExecuteAsync("DELETE FROM items WHERE " + atPole);
            writer.LastQueryIndexEntriesRead.ShouldBeGreaterThan(0);
            (await PostingsAsync(database, writer.CurrentTransaction!.Context.Snapshot)).ShouldHaveSingleItem().Id.ShouldBe("a");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Cancellation after multiple GEO tombstones undoes the statement")]
    public async Task PutAsync_CancelDuringPostingChanges_ShouldRestoreAllCells()
    {
        await using var engine = DocumentDatabaseEngine.Create("undo", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        await items.PutAsync(session, "a", Content(Multi));
        await session.ExecuteAsync(Create);
        await using var pin = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
        var before = await PostingsAsync(database, pin.Context.Snapshot);
        await pin.CommitAsync();
        using var stop = new CancellationTokenSource();
        database.Catalog.AfterIndexPostingApplied = count => { if (count == 2) { stop.Cancel(); } };
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await items.PutAsync(session, "a", Content(Point), cancellationToken: stop.Token));
        }
        finally { database.Catalog.AfterIndexPostingApplied = null; }
        await using var check = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
        (await PostingsAsync(database, check.Context.Snapshot)).ShouldBe(before);
        await check.RollbackAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - A crash after a durable GEO build chunk leaves no visible definition or owned pages")]
    public async Task Open_UnpublishedBuild_ShouldRecoverAndRebuild()
    {
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = DocumentDatabaseEngine.Create("crash", new()
        {
            StorageStrategy = strategy,
            Durability = StorageCommitDurability.Synchronous
        });
        var database = await engine.CreateDatabaseAsync("source");
        await using var writer = await database.CreateSessionAsync();
        var items = await writer.CreateCollectionAsync("items");
        for (int i = 0; i < 12; i++) { await items.PutAsync(writer, i.ToString(), Content(Multi)); }
        database.Coordinator.Checkpoint(CancellationToken.None);
        int chunks = 0;
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage != "build-chunk" || ++chunks != 1) { return; }
            database.DataStorage.WriteBackDirtyPages(int.MaxValue);
            database.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
            strategy.CopyDatabase("source", "cut");
        };
        try { await writer.ExecuteAsync(Create); }
        finally { database.Catalog.AfterIndexRetirementMutation = null; }
        chunks.ShouldBeGreaterThan(1);

        await using var opened = await engine.OpenDatabaseAsync("cut");
        await using var reader = await opened.CreateSessionAsync();
        (await DocumentSubqueryTests.RowsAsync(reader, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
        for (int i = 0; i < 8; i++) { opened.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        opened.DataStorage.GetIndexOwners(0).ShouldBeEmpty();
        var exact = await IdsAsync(reader, near);
        exact.ShouldBe(["0", "1"]);
        await reader.ExecuteAsync(Create);
        (await IdsAsync(reader, near)).ShouldBe(exact);
        reader.LastQueryIndexEntriesRead.ShouldBeGreaterThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - GEO parsing exceeds a small build or update grant before applying postings")]
    public async Task Execute_TightBudget_ShouldLeaveDefinitionAndDocumentUntouched()
    {
        await using var engine = DocumentDatabaseEngine.Create("budget", new() { StatementMemoryBudget = 256 * 1024 });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        var large = Content("{\"type\":\"LineString\",\"coordinates\":[" +
            string.Join(',', Enumerable.Repeat("[1,0],[2,0]", 250)) + "]}");
        await items.PutAsync(session, "a", large);

        await DocumentSearchTests.RefuseAsync(session, Create, "CD05018");
        (await DocumentSubqueryTests.RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
        await items.PutAsync(session, "a", Content(Point));
        await session.ExecuteAsync(Create);
        int changes = 0;
        database.Catalog.AfterIndexPostingApplied = _ => changes++;
        try
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await items.PutAsync(session, "a", large));
            failure.Diagnostics.First().Code.ShouldBe("CD05018");
        }
        finally { database.Catalog.AfterIndexPostingApplied = null; }
        changes.ShouldBe(0);
        (await IdsAsync(session, "SELECT META().id FROM items WHERE GEO_WITHIN_DISTANCE(p,{type:'Point',coordinates:[12,23]},0)")).ShouldBe(["a"]);
        await DocumentSearchTests.RefuseAsync(session, near.Replace("LIMIT 2", "LIMIT 4096"), "CD05018");
        database.IsOffline.ShouldBeFalse();
    }
}
