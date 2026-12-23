using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.FormatProbeFixture;

internal static class DatabaseLeaseProbe
{
    private const string noLocks = "Database 'sales' cannot restart creation automatically. This file system or runtime setting provides no exclusive file locks, so the engine cannot prove that no other process uses the files. If no other process uses them, call DropDatabaseAsync, then create the database again with CreateDatabaseAsync.";

    // The parent holds the data file exclusively throughout this process.
    internal static async Task OpenAsync(string root, string model, bool declare)
    {
        DatabaseEngine? engine = null;
        try
        {
            engine = await BuildAsync(root, model, declare);
            if (!declare) { await engine.OpenDatabaseAsync("sales"); }
        }
        catch (DatabaseException failure) when (declare || engine is not null && !engine.TryGetDatabase("sales", out _))
        {
            Console.WriteLine($"REFUSED {failure.Diagnostics.Single().Code}");
        }
        finally
        {
            if (engine is not null) { await engine.DisposeAsync(); }
        }
    }

    // The caller disables Unix file locking in this mode. Windows sharing still applies.
    internal static async Task RunAsync(string root, string model)
    {
        string directory = Path.Combine(root, "sales");
        await using (var seed = await BuildAsync(root, model))
        {
            await seed.CreateDatabaseAsync("Sales");
        }

        await using (var fresh = await BuildAsync(root, model))
        {
            if ((await fresh.OpenDatabaseAsync("sales")).Name.ToString() != "Sales")
            {
                throw new InvalidOperationException("Reopen lost the original database name.");
            }
        }
        await using (var declared = await BuildAsync(root, model, declare: true))
        {
            if (!declared.TryGetDatabase("sales", out var existing) || existing.Name.ToString() != "Sales")
            {
                throw new InvalidOperationException("The declaration failed to open the existing database.");
            }
        }
        await DropAsync(root, directory, model);

        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, model + ".dat"), new byte[Page.Size]);
        File.WriteAllBytes(Path.Combine(directory, model + ".log"), []);
        File.WriteAllBytes(Path.Combine(directory, model + ".bak"), []);
        await CheckRestartAsync(root, directory, model);
        await DropAsync(root, directory, model);

        Console.WriteLine($"DATABASE_LEASE_OK {model}");
    }

    private static async Task CheckRestartAsync(string root, string directory, string model)
    {
        var before = Directory.GetFileSystemEntries(directory).ToDictionary(path => path, File.ReadAllBytes);
        try
        {
            await using var engine = await BuildAsync(root, model, declare: true);
            if (!OperatingSystem.IsWindows() || !engine.TryGetDatabase("sales", out _))
            {
                throw new InvalidOperationException("Unexpected declared restart outcome.");
            }
        }
        catch (DatabaseException error) when (!OperatingSystem.IsWindows() &&
            error.Diagnostics.Single().Code == "CK06004" && error.Message == noLocks)
        {
            if (!Directory.GetFileSystemEntries(directory).Order().SequenceEqual(before.Keys.Order())
                || before.Any(pair => !File.ReadAllBytes(pair.Key).AsSpan().SequenceEqual(pair.Value)))
            {
                throw new InvalidOperationException("The refused restart changed the directory.", error);
            }
        }
    }

    private static async Task DropAsync(string root, string directory, string model)
    {
        await using var engine = await BuildAsync(root, model);
        await engine.DropDatabaseAsync("sales");
        if (Directory.Exists(directory)) { throw new InvalidOperationException("Drop left the directory behind."); }
    }

    private static async Task<DatabaseEngine> BuildAsync(string root, string model, bool declare = false)
    {
        switch (model)
        {
            case "sql":
                var sql = SqlDatabaseEngine.CreateBuilder("probe");
                sql.Options.RootPath = root;
                if (declare) { sql.AddDatabase("sales"); }
                return await sql.BuildAsync();
            case "keyvalue":
                var keyValue = KeyValueDatabaseEngine.CreateBuilder("probe");
                keyValue.Options.RootPath = root;
                if (declare) { keyValue.AddDatabase("sales"); }
                return await keyValue.BuildAsync();
            case "graph":
                var graph = GraphDatabaseEngine.CreateBuilder("probe");
                graph.Options.RootPath = root;
                if (declare) { graph.AddDatabase("sales"); }
                return await graph.BuildAsync();
            case "document":
                var document = DocumentDatabaseEngine.CreateBuilder("probe");
                document.Options.RootPath = root;
                if (declare) { document.AddDatabase("sales"); }
                return await document.BuildAsync();
            case "blob":
                var blob = BlobDatabaseEngine.CreateBuilder("probe");
                blob.Options.RootPath = root;
                if (declare) { blob.AddDatabase("sales"); }
                return await blob.BuildAsync();
            default:
                throw new ArgumentOutOfRangeException(nameof(model));
        }
    }
}
