using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Xunit;

using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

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
