using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.KeyValuePair.Tests;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string undoCode = "CV05004";
    private const string undoFolder = "keyvalue";
    private static bool UndoRefusalAborts => false;

    private static KeyValueDatabaseEngineBuilder CreateSpillBuilder(SpillRoot root)
    {
        var builder = CreateBuilder();
        builder.Options.RootPath = root.DirectoryPath;
        builder.Options.UndoMemoryLimit = undoMemory;
        // The copy of a crash needs idle background writers.
        builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        return builder;
    }

    private static Task PrepareUndoAsync(KeyValueDatabaseSession session) => WriteUndoAsync(session, 1, 0);

    private static async Task<Func<Task>> SetUndoSavepointAsync(KeyValueDatabase database, KeyValueDatabaseSession session, string name)
    {
        var context = session.CurrentTransaction!.Context;
        var point = await database.Coordinator.CreateSavepointAsync(context);
        return async () => await database.Coordinator.RollbackToSavepointAsync(context, point);
    }

    private static async Task WriteUndoAsync(KeyValueDatabaseSession session, int seed, int part, bool oneStatement = false)
    {
        var random = new Random(seed * 10 + part);
        bool small = part is 0 or 4;
        int[] ids = [.. Enumerable.Range(0, 800)];
        for (int pass = small ? 1 : 2; pass > 0; pass--)
        {
            random.Shuffle(ids);
            foreach (int[] chunk in ids.Take(small ? 60 : ids.Length).Chunk(oneStatement ? ids.Length : 100))
            {
                await session.ExecuteAsync(new KeyValueWriteRequest([.. chunk.Select(id =>
                {
                    byte[] key = Encoding.UTF8.GetBytes(id.ToString("D4") + new string('k', 200));
                    return random.Next(4) == 0 ? (KeyValueRequest)new KeyValueDeleteRequest(key)
                        : new KeyValuePutRequest(key, BitConverter.GetBytes(random.NextInt64()));
                })]));
            }
        }
    }

    private static async Task<string> ReadUndoAsync(KeyValueDatabaseSession session)
    {
        var rows = new List<string>();
        await KeyValueStatisticsTests.AssertMatchesScanAsync(session, default);
        await foreach (var entry in session.Database.ScanAsync(session))
        {
            var value = (await session.Database.GetAsync(session, entry.Key))!.Value;
            value.Value.ToArray().ShouldBe(entry.Value.ToArray());
            rows.Add(Encoding.UTF8.GetString(entry.Key.Span[..4]) + "=" + Convert.ToHexString(entry.Value.Span));
        }
        return string.Join("/", rows);
    }
}
