using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.Transactions;

// Deviates from RootNamespace to supply this model's B+Tree to the shared contract.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Index maintenance protects a snapshot and releases a deleted range")]
    [InlineData("delete")]
    [InlineData("reopen")]
    public Task IndexMaintenanceWorker_DeletedRange_ShouldProtectSnapshotAndReleasePages(string scenario)
        => CheckIndexWorkerAsync<KeyValueDatabase>(scenario, SeedRangeAsync, FindTree, DeleteRangeAsync, null);

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A failed index visit leaves the database online")]
    public Task IndexMaintenanceWorker_Failure_ShouldKeepDatabaseOnline()
        => CheckIndexFailureAsync<KeyValueDatabase>();

    private static async Task SeedRangeAsync(KeyValueDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        for (int i = 0; i < rangeSize; i++)
        {
            await database.PutAsync(session, RangeKey(i), new byte[] { 7 });
        }
    }

    private static (BTreeIndex, ulong, BTreePruneQueue) FindTree(KeyValueDatabase database, TransactionSnapshot snapshot)
    {
        var registration = database.IndexManager.ExportRegistrations().Single();
        ulong owner = registration.ObjectId;
        database.IndexManager.TryGetIndex(owner, registration.Definition.Name, out var tree).ShouldBeTrue();
        return (tree, owner, database.IndexPruning);
    }

    private static byte[] RangeKey(int i) => Encoding.UTF8.GetBytes($"{i:D4}{new string('x', 180)}");

    private static async Task DeleteRangeAsync(KeyValueDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        for (int i = 0; i < rangeSize; i++)
        {
            await database.TryDeleteAsync(session, RangeKey(i));
        }
    }
}
