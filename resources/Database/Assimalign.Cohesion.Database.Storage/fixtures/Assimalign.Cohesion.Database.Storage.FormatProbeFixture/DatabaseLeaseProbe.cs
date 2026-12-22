using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.FormatProbeFixture;

internal static class DatabaseLeaseProbe
{
    private const string signature = "COHSQLCREATE1\n";
    private const string noLocks = "Database 'sales' cannot restart creation automatically. This file system or runtime setting provides no exclusive file locks, so the engine cannot prove that no other process uses the files. If no other process uses them, call DropDatabaseAsync, then create the database again with CreateDatabaseAsync.";

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_BeforeProvisioning")]
    private static extern void BeforeProvisioning(SqlDatabaseEngine engine, Action<SqlDatabase> observe);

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
        string claim = Path.Combine(directory, "sql.create");
        await using (var seed = await BuildAsync(root, model))
        {
            bool observed = false;
            if (seed is SqlDatabaseEngine sql)
            {
                BeforeProvisioning(sql, _ => observed = File.ReadAllText(claim) == signature);
            }
            await seed.CreateDatabaseAsync("Sales");
            if (model == "sql" && (!observed || File.Exists(claim)))
            {
                throw new InvalidOperationException("SQL must issue the claim before provisioning and remove it before returning.");
            }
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
        if (model == "sql")
        {
            File.WriteAllText(claim, signature);
            await using var reopen = await BuildAsync(root, model);
            await reopen.OpenDatabaseAsync("sales");
            if (File.Exists(claim)) { throw new InvalidOperationException("Open did not finish the SQL claim."); }
        }
        await DropAsync(root, directory, model);

        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, model + ".dat"), new byte[Page.Size]);
        File.WriteAllBytes(Path.Combine(directory, model + ".log"), []);
        File.WriteAllBytes(Path.Combine(directory, model + ".bak"), []);
        await CheckRestartAsync(root, directory, model);
        await DropAsync(root, directory, model);

        if (model == "sql")
        {
            // Copy the initial two pages before close writes a checkpoint. Only the
            // catalog header is short, so this reaches SQL's separate catalog restart.
            Directory.CreateDirectory(directory);
            var data = new MemoryStream();
            var journal = new MemoryStream();
            var backup = new MemoryStream();
            using (SqlStorage.Create(data, journal, backup, "sales"))
            {
                if (data.Length != 2 * Page.Size) { throw new InvalidOperationException("Expected the two-page initial image."); }
                File.WriteAllBytes(Path.Combine(directory, "sql.dat"), data.ToArray());
                File.WriteAllBytes(Path.Combine(directory, "sql.log"), journal.ToArray());
                File.WriteAllBytes(Path.Combine(directory, "sql.bak"), backup.ToArray());
            }
            File.WriteAllText(claim, signature);
            File.WriteAllBytes(Path.Combine(directory, "catalog.dat"), [1]);
            await CheckRestartAsync(root, directory, model);
        }
        Console.WriteLine($"DATABASE_LEASE_OK {model}");
    }

    private static async Task CheckRestartAsync(string root, string directory, string model)
    {
        var before = Directory.GetFileSystemEntries(directory).ToDictionary(path => path, File.ReadAllBytes);
        try
        {
            await using var engine = await BuildAsync(root, model, declare: true);
            if (!OperatingSystem.IsWindows() || !engine.TryGetDatabase("sales", out _)
                || File.Exists(Path.Combine(directory, "sql.create")))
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
