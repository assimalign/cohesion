using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string undoCode = "CB05001";
    private const string undoFolder = "blob";
    private static bool UndoRefusalAborts => true;

    private static BlobDatabaseEngineBuilder CreateSpillBuilder(SpillRoot root)
    {
        var builder = CreateBuilder();
        builder.Options.RootPath = root.DirectoryPath;
        // A blob records 17 bytes of undo per row, so half the limit keeps its test small.
        builder.Options.UndoMemoryLimit = undoMemory / 2;
        // The copy of a crash needs idle background writers.
        builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        return builder;
    }

    private static async Task PrepareUndoAsync(BlobDatabaseSession session)
    {
        await session.CreateContainerAsync("undone");
        await WriteUndoAsync(session, 1, 0);
    }

    private static async Task<Func<Task>> SetUndoSavepointAsync(BlobDatabase database, BlobDatabaseSession session, string name)
    {
        var context = session.CurrentTransaction!.Context;
        var point = await database.Coordinator.CreateSavepointAsync(context);
        return async () => await database.Coordinator.RollbackToSavepointAsync(context, point);
    }

    private static async Task WriteUndoAsync(BlobDatabaseSession session, int seed, int part, bool oneStatement = false)
    {
        var random = new Random(seed * 10 + part);
        var container = await session.GetContainerAsync("undone");
        if (oneStatement)
        {
            await UploadAsync("large", 40 << 20);
            return;
        }
        for (int count = part is 0 or 4 ? 15 : 2_500; count > 0; count--)
        {
            string name = Name(random.Next(600));
            if (random.Next(4) == 0) { await container.DeleteAsync(name); }
            else { await UploadAsync(name, random.Next(400)); }
        }
        if (part is not (0 or 4)) { await UploadAsync("block", 8 << 20); }

        async Task UploadAsync(string name, int length)
        {
            var content = new byte[Math.Min(length, 1 << 20)];
            random.NextBytes(content);
            await using var stream = await container.OpenWriteAsync(name);
            for (int written = 0; written < length; written += content.Length)
            { await stream.WriteAsync(content.AsMemory(0, Math.Min(content.Length, length - written))); }
        }

        static string Name(int id) => $"{id:D4}-{new string('n', 200)}";
    }

    private static async Task<string> ReadUndoAsync(BlobDatabaseSession session)
    {
        var rows = new List<string>();
        var container = await session.GetContainerAsync("undone");
        await foreach (var blob in container.GetBlobsAsync())
        {
            await using var content = await container.OpenReadAsync(blob.Name);
            rows.Add($"{blob.Name[..Math.Min(5, blob.Name.Length)]}:{blob.Length}:{Convert.ToHexString(await SHA256.HashDataAsync(content))}");
        }
        return string.Join("/", rows);
    }
}
