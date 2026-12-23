using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentIndexOpenRecoveryTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - MERGE crash recovery restores the collection and index at the commit boundary")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_MergeCrashImage_ShouldRecoverCommittedImagesAsync(bool committed)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = guard.Token;
        var storage = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = DocumentDatabaseEngine.Create("merge-recovery", new()
        {
            StorageStrategy = storage,
            Durability = StorageCommitDurability.Synchronous,
            MaintenanceInterval = TimeSpan.FromHours(1),
            CheckpointInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("source", token);
        await using var writer = await database.CreateSessionAsync(token);
        await writer.CreateCollectionAsync("items", token);
        await writer.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('u',{n:1}),('d',{n:2})", cancellationToken: token);
        await writer.ExecuteAsync("CREATE INDEX by_n ON items(n)", cancellationToken: token);
        database.Coordinator.Checkpoint(token);
        await using var transaction = await writer.BeginTransactionAsync(token);

        // Act. Capture dirty data pages and journal bytes while the source engine is still open.
        var result = await writer.ExecuteAsync("MERGE INTO items t USING [{k:'u',n:3},{k:'d',n:4},{k:'i',n:5}] AS s ON KEY s.k" +
            " WHEN MATCHED THEN UPDATE SET t.n = s.n WHERE s.k = 'u' WHEN MATCHED THEN DELETE WHERE s.k = 'd'" +
            " WHEN NOT MATCHED THEN INSERT {n:s.n}", cancellationToken: token);
        result.AffectedCount.ShouldBe(3);
        if (committed) { await transaction.CommitAsync(token); }
        database.DataStorage.WriteBackDirtyPages(int.MaxValue);
        database.DataStorage.WriteAheadJournal.Flush(forceDurable: false);
        storage.CopyDatabase("source", "image");
        var recovered = await engine.OpenDatabaseAsync("image", token);

        // Assert. Check each index key, including the retired values, against the recovered images.
        await using var reader = await recovered.CreateSessionAsync(token);
        var rows = await DocumentSubqueryTests.RowsAsync(reader, "SELECT META().id AS id, n FROM items ORDER BY id");
        rows.Select(row => (row.GetString(0).ShouldNotBeNull(), row.GetValue(1))).ShouldBe(committed
            ? new[] { ("i", (object?)5m), ("u", 3m) }
            : new[] { ("d", (object?)2m), ("u", 1m) });
        await using var snapshot = await reader.BeginTransactionAsync(token);
        var collection = recovered.Catalog.FindCollection("items", snapshot.Context.Snapshot)!.Value;
        for (int value = 1; value <= 5; value++)
        {
            var entries = await recovered.Catalog.SearchIndexAsync(collection.Id, "by_n", (decimal)value, true, (decimal)value, true, snapshot.Context.Snapshot, token);
            entries.Select(entry => entry.Id).ShouldBe(rows.Where(row => Equals(row.GetValue(1), (decimal)value)).Select(row => row.GetString(0)));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Orphan receipts and open-time detach commits converge twice (#1808)")]
    [InlineData("orphan")]
    [InlineData("detach")]
    [InlineData("drop")]
    public async Task OpenDatabaseAsync_InterruptedRetirement_ShouldKeepExactSurvivingOwner(string kind)
    {
        // Arrange.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = DocumentDatabaseEngine.Create("open-receipts", new()
        { StorageStrategy = strategy, MaintenanceInterval = TimeSpan.FromHours(1), CheckpointInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("source", guard.Token);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        var collection = await writer.CreateCollectionAsync("items", guard.Token);
        await collection.PutAsync(writer, "one", "{\"v\":1}"u8.ToArray(), cancellationToken: guard.Token);
        await writer.ExecuteAsync("CREATE INDEX kept ON items(v)", cancellationToken: guard.Token);
        var kept = database.DataStorage.GetIndexOwners(0).ShouldHaveSingleItem();
        var keptPages = database.DataStorage.GetOwnerIndexPages(kept.OwnerId).ToArray();
        var metadataPin = await database.Coordinator.BeginSnapshotPinAsync(guard.Token);
        Guid collectionId = database.Catalog.FindCollection("items", metadataPin.Snapshot)!.Value.Id;
        await database.Coordinator.RollbackAsync(metadataPin, guard.Token);
        ulong abandoned = 0;
        if (kind == "orphan")
        {
            abandoned = (ulong)database.DataStorage.ReserveTransactionSequence();
            using (var admission = TransactionCheckpointInterlock.ForStorage(database.DataStorage).Enter("SeedOrphan", cancellationToken: guard.Token))
            using (var bracket = database.DataStorage.BeginTransaction())
            {
                using var page = database.DataStorage.AllocatePageForWrite(bracket, PageType.Index, ownerId: abandoned);
                page.MarkDirty();
                bracket.Commit();
            }
            database.Coordinator.Checkpoint(guard.Token);
            strategy.CopyDatabase("source", "image");
        }
        else if (kind == "drop")
        {
            await writer.ExecuteAsync("CREATE INDEX lost ON items(v)", cancellationToken: guard.Token);
            abandoned = database.DataStorage.GetIndexOwners(kept.OwnerId).Single().OwnerId;
            var dropPin = await database.Coordinator.BeginSnapshotPinAsync(guard.Token);
            await writer.ExecuteAsync("DROP INDEX lost ON items", cancellationToken: guard.Token);
            database.DataStorage.GetOwnerIndexPageCount(abandoned).ShouldBeGreaterThan(0);
            strategy.CopyDatabase("source", "image");
            await database.Coordinator.RollbackAsync(dropPin, guard.Token);
        }
        else
        {
            database.Catalog.AfterIndexRetirementMutation = stage =>
            {
                if (stage != "build-root") { return; }
                abandoned = database.DataStorage.GetIndexOwners(kept.OwnerId).Single().OwnerId;
                strategy.CopyDatabase("source", "image");
                throw new InvalidOperationException("injected root boundary");
            };
            try { await Should.ThrowAsync<InvalidOperationException>(async () => await writer.ExecuteAsync("CREATE INDEX lost ON items(v)", cancellationToken: guard.Token)); }
            finally { database.Catalog.AfterIndexRetirementMutation = null; }
        }
        int captures = 0;
        FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () => strategy.CopyDatabase("image", "open" + captures++);

        // Act: each image interrupts an actual open-time detach or receipt-insert bracket.
        DocumentDatabase opened;
        try { opened = await engine.OpenDatabaseAsync("image", guard.Token); }
        finally { FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null; }
        await opened.DisposeAsync();
        if (kind != "drop") { captures.ShouldBeGreaterThan(0); }

        // Assert: exact pages, registrations and surviving seeks after two reopens.
        for (int image = -1; image < captures; image++)
        {
            string name = image < 0 ? "image" : "open" + image;
            for (int reopen = 0; reopen < 2; reopen++)
            {
                var recovered = await engine.OpenDatabaseAsync(name, guard.Token);
                for (int pass = 0; pass < 8; pass++) { recovered.Coordinator.RunVersionPurgePass(guard.Token); }
                recovered.DataStorage.GetOwnerIndexPages(abandoned).ShouldBeEmpty();
                recovered.DataStorage.GetOwnerIndexPages(kept.OwnerId).ShouldBe(keptPages);
                recovered.DataStorage.GetIndexOwners(0).Select(owner => owner.OwnerId).ShouldBe([kept.OwnerId]);
                var pin = await recovered.Coordinator.BeginSnapshotPinAsync(guard.Token);
                try
                {
                    recovered.Catalog.GetIndexes(collectionId, pin.Snapshot).Select(index => index.Name).ShouldBe(["kept"]);
                    (await recovered.Catalog.SearchIndexAsync(collectionId, "kept", 1m, true, 1m, true, pin.Snapshot, guard.Token)).ShouldHaveSingleItem();
                }
                finally { await recovered.Coordinator.RollbackAsync(pin, guard.Token); }
                using (var registrations = recovered.DataStorage.GetUnitIterator(1))
                { int count = 0; while (registrations.MoveNext()) { count++; } count.ShouldBe(1); }
                await recovered.DisposeAsync();
            }
        }
    }
}
