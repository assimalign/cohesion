using System;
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

using static Assimalign.Cohesion.Database.Documents.Tests.DocumentVectorTests;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentSpatialRecoveryTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Spatial prefix changes recover with the cells and survive clean reopen")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_CrashDuringSpatialMoves_ShouldRecoverOnlyCommittedPostings(bool geo)
    {
        // Arrange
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
        var items = await writer.CreateCollectionAsync("items");
        string method = geo ? "GEO" : "PLANAR";
        string point = SpatialNearestWorkload.Point(geo, (12, 23));
        var keyed = Encoding.UTF8.GetBytes("{\"p\":" + point + "}");
        var missing = "{}"u8.ToArray();
        var other = "{\"p\":null}"u8.ToArray();
        await items.PutAsync(writer, "e", missing);
        await items.PutAsync(writer, "d", other);
        await items.PutAsync(writer, "c", keyed);
        await writer.ExecuteAsync($"CREATE INDEX points ON items(p) USING {method}");
        await items.PutAsync(writer, "b", missing);
        await items.PutAsync(writer, "a", other);
        database.Coordinator.Checkpoint(CancellationToken.None);

        // Act
        await using (var transaction = await writer.BeginTransactionAsync())
        {
            database.Catalog.AfterIndexPostingApplied = count => { if (count == 1) { Capture("tombstoned"); } };
            try { await items.PutAsync(writer, "a", keyed); }
            finally { database.Catalog.AfterIndexPostingApplied = null; }
            await items.PutAsync(writer, "b", other);
            await items.PutAsync(writer, "c", missing);
            (await items.DeleteAsync(writer, "d")).ShouldBeTrue();
            await items.PutAsync(writer, "f", other);
            Capture("uncommitted");
            await transaction.CommitAsync();
        }
        Capture("committed");
        await writer.DisposeAsync();
        await database.DisposeAsync();

        // Assert
        foreach (string image in new[] { "tombstoned", "uncommitted", "committed", "source" })
        {
            bool committed = image is "committed" or "source";
            await using var opened = await engine.OpenDatabaseAsync(image);
            await using var reader = await opened.CreateSessionAsync();
            string query = $"SELECT META().id FROM items ORDER BY {method}_DISTANCE(p,{point}) LIMIT 5";
            string[] expected = committed ? ["b", "c", "e", "f", "a"] : ["a", "b", "d", "e", "c"];
            (await IdsAsync(reader, query)).ShouldBe(expected, image);
            reader.LastQueryIndexEntriesRead.ShouldBe(5, image);

            // Check the tree itself. Resolving only the returned rows could
            // hide a stale posting whose catalog version is already invisible.
            await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
            var snapshot = pin.Context.Snapshot;
            var collection = opened.Catalog.FindCollection("items", snapshot)!.Value;
            var index = opened.Catalog.GetIndexes(collection.Id, snapshot).Single();
            var postings = new List<(string Id, int Prefix)>();
            await using (var cursor = opened.Catalog.ResolveIndex(index).OpenCursor(snapshot, IndexKeyRange.All))
            {
                while (await cursor.MoveNextAsync(CancellationToken.None))
                {
                    var entry = opened.Catalog.PostingDocument(collection.Id, cursor.CurrentEntryReference, snapshot);
                    byte lead = cursor.CurrentKey.Encoded.Span[0];
                    postings.Add((entry.ShouldNotBeNull(image).Id, lead < 0xC0 ? 0 : lead));
                }
            }
            (string, int)[] order = committed
                ? [("a", 0), ("c", 0xC0), ("e", 0xC0), ("b", 0xC1), ("f", 0xC1)]
                : [("c", 0), ("b", 0xC0), ("e", 0xC0), ("a", 0xC1), ("d", 0xC1)];
            postings.ToArray().ShouldBe(order, image);
            await pin.RollbackAsync();
            await reader.ExecuteAsync("DROP INDEX points ON items");
            (await IdsAsync(reader, query)).ShouldBe(expected, image);
            for (int i = 0; i < 8; i++) { opened.Coordinator.RunVersionPurgePass(CancellationToken.None); }
            opened.DataStorage.GetIndexOwners(0).ShouldBeEmpty();
        }

        void Capture(string image)
        {
            database.DataStorage.WriteBackDirtyPages(int.MaxValue);
            database.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
            strategy.CopyDatabase("source", image);
        }
    }
}
