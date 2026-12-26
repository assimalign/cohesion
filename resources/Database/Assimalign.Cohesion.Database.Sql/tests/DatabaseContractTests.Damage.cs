using System.Linq;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static async Task PrepareDamageAsync(SqlDatabaseSession session)
        => await session.ExecuteAsync("CREATE TABLE damaged (k INT PRIMARY KEY, p TEXT)");

    private static async Task WriteDamageRowsAsync(SqlDatabaseSession session, int first, int count)
        => await session.ExecuteAsync("INSERT INTO damaged VALUES "
            + string.Join(",", Enumerable.Range(first, count).Select(k => $"({k},'{DamageText(k)}')")));

    private static async Task<string?> ReadDamageRowAsync(SqlDatabase database, int number)
    {
        await using var session = await database.CreateSessionAsync();
        await using var result = (await session.ExecuteAsync($"SELECT p FROM damaged WHERE k = {number}")).ShouldBeAssignableTo<DatabaseResultSet>();
        string? text = null;
        await foreach (var row in result.GetRowsAsync()) { text = (string?)row.GetValue(0); }
        return text;
    }
}
