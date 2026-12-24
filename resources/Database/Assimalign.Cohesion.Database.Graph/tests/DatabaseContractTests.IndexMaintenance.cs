using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Xunit;

using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

// Deviates from RootNamespace to supply this model's B+Tree to the shared contract.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Index maintenance protects a snapshot and releases a deleted range")]
    [InlineData("delete")]
    [InlineData("reopen")]
    [InlineData("drop")]
    public Task IndexMaintenanceWorker_DeletedRange_ShouldProtectSnapshotAndReleasePages(string scenario)
        => CheckIndexWorkerAsync<GraphDatabase>(scenario, SeedRangeAsync, FindTree, DeleteRangeAsync, DropTreeAsync);

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - A failed index visit leaves the database online")]
    public Task IndexMaintenanceWorker_Failure_ShouldKeepDatabaseOnline()
        => CheckIndexFailureAsync<GraphDatabase>();

    private static async Task SeedRangeAsync(GraphDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("FOR k IN [" + string.Join(',', Enumerable.Range(1, rangeSize))
            + "] INSERT (:N {p:'" + new string('x', 300) + "'})");
        await session.ExecuteAsync("CREATE INDEX ix FOR (n:N) ON (n.p)");
    }

    private static (BTreeIndex, ulong, BTreePruneQueue) FindTree(GraphDatabase database, TransactionSnapshot snapshot)
    {
        ulong owner = database.Store.GetIndexIdentities(snapshot).Single(item => item.Label == "N").Id;
        return (Resolve(database.Store, owner), owner, database.Store.IndexPruning);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ResolveIndex")]
    private static extern BTreeIndex Resolve(GraphStore store, ulong id);

    private static async Task DeleteRangeAsync(GraphDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("MATCH (n:N) DELETE n");
    }

    private static async Task DropTreeAsync(GraphDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("DROP INDEX ix");
    }
}
