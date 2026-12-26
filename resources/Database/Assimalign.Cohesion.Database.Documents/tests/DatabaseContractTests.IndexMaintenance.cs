using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

// Deviates from RootNamespace to supply this model's B+Tree to the shared contract.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Documents] - Index maintenance protects a snapshot and releases a deleted range")]
    [InlineData("delete")]
    [InlineData("reopen")]
    [InlineData("drop")]
    public Task IndexMaintenanceWorker_DeletedRange_ShouldProtectSnapshotAndReleasePages(string scenario)
        => CheckIndexWorkerAsync<DocumentDatabase>(scenario, SeedRangeAsync, FindTree, DeleteRangeAsync, DropTreeAsync);

    [Fact(DisplayName = "Cohesion Test [Database.Documents] - A failed index visit leaves the database online")]
    public Task IndexMaintenanceWorker_Failure_ShouldKeepDatabaseOnline()
        => CheckIndexFailureAsync<DocumentDatabase>();

    [Fact(DisplayName = "Cohesion Test [Database.Documents] - Index maintenance removes the deleted texts of a full-text index")]
    public Task IndexMaintenanceWorker_DeletedTexts_ShouldRemoveThem()
        => CheckIndexSweepAsync<DocumentDatabase>(async database =>
        {
            await using var session = await database.CreateSessionAsync();
            await session.ExecuteAsync("CREATE COLLECTION items");
            await session.ExecuteAsync("CREATE INDEX ix ON items (v) USING FTS");
            await InsertSweptAsync(database, i => $"'word{i} shared'");
        }, database => database.Catalog.IndexPruning, DeleteRangeAsync, async database =>
        {
            var pin = await database.Coordinator.BeginSnapshotPinAsync(default);
            var index = database.Catalog.ResolvePostings(FindSwept(database, pin.Snapshot));
            await database.Coordinator.RollbackAsync(pin, default);
            return index.GetCounters(new IndexKey("shared"u8.ToArray())).EntryCount;
        });

    [Fact(DisplayName = "Cohesion Test [Database.Documents] - Index maintenance removes the deleted vectors of a vector index")]
    public Task IndexMaintenanceWorker_DeletedVectors_ShouldRemoveThem()
        => CheckIndexSweepAsync<DocumentDatabase>(async database =>
        {
            await using var session = await database.CreateSessionAsync();
            await session.ExecuteAsync("CREATE COLLECTION items");
            await session.ExecuteAsync("CREATE VECTOR INDEX ix ON items (v VECTOR) WITH {\"dimension\":2,\"similarity\":\"euclidean\"}");
            await InsertSweptAsync(database, i => $"[{i},1]");
        }, database => database.Catalog.IndexPruning, DeleteRangeAsync, async database =>
        {
            // A search that may visit one vector stops there as long as the index holds two of them.
            var pin = await database.Coordinator.BeginSnapshotPinAsync(default);
            var index = database.Catalog.ResolveGraph(FindSwept(database, pin.Snapshot));
            await using var scan = index.OpenScan(pin.Snapshot, DatabaseVector.Create([1f, 1f]), maxVisits: 1);
            (await scan.ReadBatchAsync(1)).Length.ShouldBe(0);
            await database.Coordinator.RollbackAsync(pin, default);
            return scan.StoppedAtBound ? 1 : 0;
        });

    private static async Task InsertSweptAsync(DocumentDatabase database, Func<int, string> value)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES " + string.Join(',', Enumerable.Range(1, rangeSize)
            .Select(i => $"('{i:D4}', {{\"v\":{value(i)}}})")));
    }

    private static DocumentIndexMetadata FindSwept(DocumentDatabase database, TransactionSnapshot snapshot)
        => database.Catalog.GetIndexes(database.Catalog.FindCollection("items", snapshot)!.Value.Id, snapshot).Single(item => item.Name == "ix");

    private static async Task SeedRangeAsync(DocumentDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items", default);
        string prefix = new('x', 300);
        for (int i = 0; i < rangeSize; i++)
        {
            var json = Encoding.UTF8.GetBytes($"{{\"v\":\"{prefix}{i:D4}\"}}");
            await collection.PutAsync(session, i.ToString(), json);
        }
        await session.ExecuteAsync("CREATE INDEX ix ON items(v)");
    }

    private static (BTreeIndex, ulong, BTreePruneQueue) FindTree(DocumentDatabase database, TransactionSnapshot snapshot)
    {
        var collection = database.Catalog.FindCollection("items", snapshot)!.Value;
        var metadata = database.Catalog.GetIndexes(collection.Id, snapshot).Single(item => item.Name == "ix");
        return (database.Catalog.ResolveIndex(metadata), metadata.ObjectId, database.Catalog.IndexPruning);
    }

    private static async Task DeleteRangeAsync(DocumentDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("DELETE FROM items");
    }

    private static async Task DropTreeAsync(DocumentDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("DROP INDEX ix ON items");
    }
}
