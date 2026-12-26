using System.Linq;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Documents;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static async Task PrepareDamageAsync(DocumentDatabaseSession session)
    {
        await session.CreateCollectionAsync("damaged");
        await session.ExecuteAsync("CREATE UNIQUE INDEX by_k ON damaged(k)");
    }

    private static async Task WriteDamageRowsAsync(DocumentDatabaseSession session, int first, int count)
        => await session.ExecuteAsync("INSERT INTO damaged (KEY, VALUE) VALUES "
            + string.Join(",", Enumerable.Range(first, count).Select(k => $"('k{k}',{{k:{k},p:'{DamageText(k)}'}})")));

    private static async Task<string?> ReadDamageRowAsync(DocumentDatabase database, int number)
    {
        await using var session = await database.CreateSessionAsync();
        await using var result = (await session.ExecuteAsync($"SELECT d.p FROM damaged d WHERE d.k = {number}")).ShouldBeAssignableTo<DatabaseResultSet>();
        string? text = null;
        await foreach (var row in result.GetRowsAsync()) { text = row.GetValue(0)?.ToString(); }
        return text;
    }
}
