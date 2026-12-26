using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static async Task PrepareDamageAsync(BlobDatabaseSession session) => await session.CreateContainerAsync("damaged");

    // The text of a row is content. A damaged page of the catalog stops every open.
    private static async Task WriteDamageRowsAsync(BlobDatabaseSession session, int first, int count)
    {
        var container = await session.GetContainerAsync("damaged");
        foreach (int number in Enumerable.Range(first, count))
        {
            await using var stream = await container.OpenWriteAsync($"row-{number}");
            await stream.WriteAsync(Encoding.UTF8.GetBytes(DamageText(number)));
        }
    }

    private static async Task<string?> ReadDamageRowAsync(BlobDatabase database, int number)
    {
        await using var session = await database.CreateSessionAsync();
        var container = await session.GetContainerAsync("damaged");
        using var reader = new StreamReader(await container.OpenReadAsync($"row-{number}"));
        return await reader.ReadToEndAsync();
    }
}
