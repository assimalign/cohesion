using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.KeyValuePair;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static Task PrepareDamageAsync(KeyValueDatabaseSession session) => Task.CompletedTask;

    private static async Task WriteDamageRowsAsync(KeyValueDatabaseSession session, int first, int count)
        => await session.ExecuteAsync(new KeyValueWriteRequest([.. Enumerable.Range(first, count).Select(k =>
            new KeyValuePutRequest(BitConverter.GetBytes(k), Encoding.UTF8.GetBytes(DamageText(k))))]));

    private static async Task<string?> ReadDamageRowAsync(KeyValueDatabase database, int number)
    {
        await using var session = await database.CreateSessionAsync();
        var entry = await database.GetAsync(session, BitConverter.GetBytes(number));
        return entry is null ? null : Encoding.UTF8.GetString(entry.Value.Value.Span);
    }
}
