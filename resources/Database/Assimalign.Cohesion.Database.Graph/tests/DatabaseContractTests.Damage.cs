using System.Linq;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static async Task PrepareDamageAsync(GraphDatabaseSession session)
        => await session.ExecuteAsync("CREATE INDEX by_k FOR (n:N) ON (n.k)");

    private static async Task WriteDamageRowsAsync(GraphDatabaseSession session, int first, int count)
        => await session.ExecuteAsync("INSERT "
            + string.Join(",", Enumerable.Range(first, count).Select(k => $"(:N {{k:{k},p:'{DamageText(k)}'}})")));

    private static async Task<string?> ReadDamageRowAsync(GraphDatabase database, int number)
    {
        await using var session = await database.CreateSessionAsync();
        await using var result = (await session.ExecuteAsync($"MATCH (n:N) WHERE n.k = {number} RETURN n.p")).ShouldBeAssignableTo<DatabaseResultSet>();
        string? text = null;
        await foreach (var row in result.GetRowsAsync()) { text = (string?)row.GetValue(0); }
        return text;
    }
}
