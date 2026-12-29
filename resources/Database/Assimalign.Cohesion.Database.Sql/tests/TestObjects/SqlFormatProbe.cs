using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.FormatProbeFixture;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Prepares the SQL marker and the primary root for the crash child, which journals
/// its root change and exits while a separate physical bracket is still active.
/// </summary>
internal static class SqlFormatProbe
{
    internal static async Task SeedAsync(string root, string mode = "current")
    {
        await using (var engine = SqlDatabaseEngine.Create("seed", new() { RootPath = root }))
        {
            var database = await engine.CreateDatabaseAsync("probe", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await session.ExecuteAsync("CREATE TABLE items(id INT PRIMARY KEY, value INT)", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync("INSERT INTO items VALUES (1, 7)", cancellationToken: CancellationToken.None);
        }

        int? format = (mode.StartsWith("clean-", StringComparison.Ordinal) ? mode[6..] : mode) switch
        {
            "legacy" or "legacy-index2" or "legacy-index3" => 33,
            "format34-owner" => 34,
            "format35" => 35,
            "format36" => 36,
            "format37-index2" or "format37-index3" => 37,
            "format38-index2" or "format38-index3" => 38,
            _ => null
        };
        long rootPageId = await PrepareCatalogAsync(Path.Combine(root, "probe", "sql"), format);
        await FormatProbeCrash.SeedAsync("Sql", root, mode, rootPageId);
    }

    private static async Task<long> PrepareCatalogAsync(string path, int? format)
    {
        // Save the committed pages and journal before disposal checkpoints the copy.
        using var data = Copy(path + ".dat");
        using var journal = Copy(path + ".log");
        using var backup = Copy(path + ".bak");
        using var storage = SqlStorage.Open(data, journal, backup, checkpointOnOpen: false);
        FormatProbeSentinel.Prepare(storage, path + ".page");
        var catalog = SqlTestCatalog.Open(storage);
        if (format is { } version)
        {
            await catalog.SetRecordSpaceFormatVersionAsync(version, CancellationToken.None);
            storage.PageManager.FlushAll();
            storage.WriteAheadJournal.ReadAll().ShouldContain(record => record.Type == JournalRecordType.CommitTransaction);
        }
        File.WriteAllBytes(path + ".dat", data.ToArray());
        File.WriteAllBytes(path + ".log", journal.ToArray());
        File.WriteAllBytes(path + ".bak", backup.ToArray());
        return catalog.GetIndexRegistrations().ShouldHaveSingleItem().RootPageId;
    }

    private static MemoryStream Copy(string path)
    {
        using var source = File.OpenRead(path);
        var copy = new MemoryStream();
        source.CopyTo(copy);
        copy.Position = 0;
        return copy;
    }
}
