using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentIndexPruneTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - The coordinator prunes the current index manager after a reload (#1195)")]
    public async Task RunVersionPurgePass_ReloadedManager_ShouldPruneCurrentIndex()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("prune", new()
        {
            MaintenanceInterval = TimeSpan.FromHours(1),
            CheckpointInterval = TimeSpan.FromHours(1)
        });
        var database = await engine.CreateDatabaseAsync("db");
        var coordinator = database.Coordinator;
        await using (var session = await database.CreateSessionAsync())
        {
            await session.CreateCollectionAsync("items");
            // Publishing the full-text index replaces the index manager. Only the new one knows the probe.
            await session.ExecuteAsync("CREATE INDEX words ON items(title) USING FTS");
            await session.ExecuteAsync("CREATE INDEX probe ON items(k)");
        }
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var collection = database.Catalog.FindCollection("items", reader.Snapshot).ShouldNotBeNull();
        var metadata = database.Catalog.GetIndexes(collection.Id, reader.Snapshot).Single(index => index.Name == "probe");
        var index = database.Catalog.ResolveIndex(metadata);
        await coordinator.CommitAsync(reader);
        var creator = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await coordinator.CommitAsync(creator);
        var deleter = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await coordinator.CommitAsync(deleter);
        using (var bracket = database.DataStorage.BeginTransaction())
        {
            await index.InsertVersionAsync(bracket, IndexKey.FromInt64(1), 42, creator.Sequence, deleter.Sequence);
            bracket.Commit();
        }
        (await ExaminedAsync(coordinator, index)).ShouldBe(1);

        // Act
        coordinator.RunVersionPurgePass(CancellationToken.None).ShouldBeGreaterThanOrEqualTo(1);

        // Assert
        (await ExaminedAsync(coordinator, index)).ShouldBe(0);
    }

    private static async Task<long> ExaminedAsync(TransactionCoordinator coordinator, BTreeIndex index)
    {
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        try
        {
            await using var cursor = index.OpenCursor(reader, IndexKeyRange.All);
            (await cursor.MoveNextAsync()).ShouldBeFalse();
            return Examined(cursor);
        }
        finally { await coordinator.RollbackAsync(reader); }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_EntriesExamined")]
    private static extern long Examined(BTreeCursor cursor);
}
