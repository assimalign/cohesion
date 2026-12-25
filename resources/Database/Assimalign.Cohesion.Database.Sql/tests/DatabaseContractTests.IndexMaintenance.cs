using System.Linq;
using System.Threading.Tasks;

using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Transactions;

// Deviates from RootNamespace to supply this model's B+Tree to the shared contract.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Index maintenance protects a snapshot and releases a deleted range")]
    [InlineData("delete")]
    [InlineData("reopen")]
    [InlineData("drop")]
    public Task IndexMaintenanceWorker_DeletedRange_ShouldProtectSnapshotAndReleasePages(string scenario)
        => CheckIndexWorkerAsync<SqlDatabase>(scenario, SeedRangeAsync, FindTree, DeleteRangeAsync, DropTreeAsync);

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A failed index visit leaves the database online")]
    public Task IndexMaintenanceWorker_Failure_ShouldKeepDatabaseOnline()
        => CheckIndexFailureAsync<SqlDatabase>();

    private static async Task SeedRangeAsync(SqlDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE items (k VARCHAR(400))");
        await session.ExecuteAsync("INSERT INTO items VALUES " + string.Join(',', Enumerable.Range(1, rangeSize)
            .Select(i => $"('{i:D4}{new string('x', 300)}')")));
        await session.ExecuteAsync("CREATE INDEX ix ON items(k)");
    }

    private static (BTreeIndex, ulong, BTreePruneQueue) FindTree(SqlDatabase database, TransactionSnapshot snapshot)
    {
        var registration = database.IndexManager.ExportRegistrations().Single(item => item.Definition.Name == "ix");
        ulong owner = database.IndexManager.PageOwner(registration);
        return (database.IndexManager.FindTree(owner)!, owner, database.IndexPruning);
    }

    private static async Task DeleteRangeAsync(SqlDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("DELETE FROM items");
    }

    private static async Task DropTreeAsync(SqlDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("DROP INDEX ix ON items");
    }
}
