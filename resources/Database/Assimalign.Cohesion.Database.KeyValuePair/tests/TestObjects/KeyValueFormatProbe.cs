using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.FormatProbeFixture;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// Prepares the catalog and identifies the primary root in the model's own test assembly.
/// The crash child still exits with a live uncommitted bracket.
/// </summary>
internal static class KeyValueFormatProbe
{
    internal static async Task SeedAsync(string root, string mode = "current", int? entryFormat = null)
    {
        if (mode is "legacy" or "clean-legacy")
        {
            entryFormat = 1;
            mode = mode == "legacy" ? "current" : "clean-current";
        }

        await using (var engine = KeyValueDatabaseEngine.Create("seed", new() { RootPath = root }))
        {
            await engine.CreateDatabaseAsync("probe", CancellationToken.None);
        }

        long rootPageId = await PrepareCatalogAsync(Path.Combine(root, "probe", "keyvalue"), entryFormat);
        await FormatProbeCrash.SeedAsync("KeyValuePair", root, mode, rootPageId);
    }

    private static async Task<long> PrepareCatalogAsync(string path, int? entryFormat)
    {
        // Capture the committed marker in both the page and the journal before disposal
        // checkpoints the copy. The child opens this image with checkpointOnOpen disabled.
        using var data = Copy(path + ".dat");
        using var journal = Copy(path + ".log");
        using var backup = Copy(path + ".bak");
        using var storage = KeyValueStorage.Open(data, journal, backup, checkpointOnOpen: false);
        FormatProbeSentinel.Prepare(storage, path + ".page");
        var catalog = KeyValueCatalog.Open(storage);
        if (entryFormat is { } version)
        {
            await catalog.SetEntrySpaceFormatVersionAsync(version, CancellationToken.None);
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
