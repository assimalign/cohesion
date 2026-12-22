using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database;
namespace Assimalign.Cohesion.Database.Sql.Internal;

using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

/// <summary>
/// File-based storage strategy: each database is one directory under the root path, named for its
/// lower-case storage name (<see cref="DatabaseFileNames"/>), holding its data file set
/// (<c>sql.dat</c>, <c>sql.log</c>, <c>sql.bak</c>) and its catalog file set (<c>catalog.dat</c>,
/// <c>catalog.log</c>, <c>catalog.bak</c>).
/// </summary>
/// <remarks>
/// Every member maps the name it is given through the one shared mapping, so every spelling of a
/// name reaches the same directory on a case-sensitive file system too (#1392): before it, a
/// database created as <c>sales</c> and opened as <c>SALES</c> on Linux was not found, and the
/// engine's open-or-create made a second, empty database.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("FileSystemSqlStorageStrategy")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.FileSystemSqlStorageStrategy.DebugView))]
internal sealed class FileSystemSqlStorageStrategy : SqlStorageStrategy
{
    private readonly string _rootPath;
    private readonly StorageCommitDurability? _durability;

    internal FileSystemSqlStorageStrategy(string rootPath, StorageCommitDurability? durability = null)
    {
        _rootPath = rootPath;
        _durability = durability;
    }

    internal void CheckCreation(string name, bool create, bool declared)
        => DatabaseCreation.CheckFiles(name, DatabaseFileNames.GetDirectory(_rootPath, name), DataFileSet, create, declared,
            RefuseCreation, hasCatalog: true, claim: CreationFileName);

    private static DatabaseException RefuseCreation(string name, bool preserve)
        => new SqlDataStorageFormatException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
            preserve ? ErrorMessages.CreationStateIncomplete : ErrorMessages.CreationNotPublished, name), "CS03401");

    internal override bool RequiresRecovery(string databaseName, bool catalog, CancellationToken cancellationToken = default)
        => DatabaseRecoveryPreflight.Required(DatabaseFileNames.GetDirectory(_rootPath, databaseName), null, databaseName, GetFileSet(catalog), cancellationToken);

    /// <inheritdoc />
    public override SqlStorage CreateStorage(string databaseName, bool catalog)
    {
        var directory = DatabaseFileNames.GetDirectory(_rootPath, databaseName);

        // The data set comes first and claims the database's directory. One already there is the
        // database, or, without the data file, what an interrupted create or drop left, which a
        // drop deletes; a create takes over neither, so a stale catalog set never meets new data.
        if (!catalog && Directory.Exists(directory))
        {
            bool exists = File.Exists(DatabaseFileNames.GetFiles(directory, GetFileSet(catalog)).Data);
            string message = exists
                ? string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.FileStorageAlreadyExists, databaseName)
                : DatabaseFileNames.GetLeftoverRefusal(databaseName, directory);
            throw DatabaseException.CreateEngineFailure(exists ? "CK03001" : "CK06004", message);
        }

        Directory.CreateDirectory(directory);
        var files = DatabaseFileNames.GetFiles(directory, GetFileSet(catalog));

        var dataStream = StorageStream.FromFile(files.Data, FileMode.CreateNew, FileShare.Read);

        StorageStream? journalStream = null;
        StorageStream? backupStream = null;
        try
        {
            journalStream = StorageStream.FromFile(files.Journal, FileMode.CreateNew, FileShare.Read);
            backupStream = StorageStream.FromFile(files.Backup, FileMode.CreateNew, FileShare.Read);

            if (!catalog) { ClaimCreation(databaseName); }
            return SqlStorage.Create(dataStream, journalStream, backupStream, GetLabel(databaseName, catalog), _durability);
        }
        catch
        {
            backupStream?.Dispose();
            journalStream?.Dispose();
            dataStream.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public override SqlStorage OpenStorage(string databaseName, bool catalog, CancellationToken cancellationToken = default, bool readOnly = false)
    {
        var files = DatabaseFileNames.GetFiles(DatabaseFileNames.GetDirectory(_rootPath, databaseName), GetFileSet(catalog));

        if (!File.Exists(files.Data))
        {
            throw DatabaseException.CreateEngineFailure("CK06005", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlStorageStrategyOpenStorageDatabase, GetLabel(databaseName, catalog)));
        }

        if (!File.Exists(files.Journal) || !File.Exists(files.Backup))
        {
            throw new SqlDataStorageFormatException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.CreationSidecarMissing, databaseName), "CS03401");
        }
        var dataStream = readOnly ? new StorageStream(new FileStream(files.Data, FileMode.Open, FileAccess.Read, FileShare.Read)) : StorageStream.FromFile(files.Data, FileMode.Open, FileShare.Read);

        StorageStream? journalStream = null;
        StorageStream? backupStream = null;
        try
        {
            journalStream = readOnly ? new StorageStream(new FileStream(files.Journal, FileMode.Open, FileAccess.Read, FileShare.Read)) : StorageStream.FromFile(files.Journal, FileMode.Open, FileShare.Read);
            backupStream = readOnly ? new StorageStream(new FileStream(files.Backup, FileMode.Open, FileAccess.Read, FileShare.Read)) : StorageStream.FromFile(files.Backup, FileMode.Open, FileShare.Read);

            // Defer the open-time checkpoint: the engine's transaction coordinator
            // analyzes the recovered journal before checkpoint truncates its records.
            return SqlStorage.Open(dataStream, journalStream, backupStream, checkpointOnOpen: false, readOnly ? null : _durability, cancellationToken);
        }
        catch
        {
            backupStream?.Dispose();
            journalStream?.Dispose();
            dataStream.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public override void DropStorage(string databaseName)
        => DatabaseFileLease.Drop(databaseName, DatabaseFileNames.GetDirectory(_rootPath, databaseName), DataFileSet);

    /// <inheritdoc />
    public override bool StorageExists(string databaseName, bool catalog)
        => File.Exists(DatabaseFileNames.GetFiles(DatabaseFileNames.GetDirectory(_rootPath, databaseName), GetFileSet(catalog)).Data);

    internal override IEnumerable<DatabaseName> GetDatabaseNames()
    {
        foreach (string directory in Directory.EnumerateDirectories(_rootPath))
        {
            string name = Path.GetFileName(directory);
            if (DatabaseFileNames.IsStorageName(name) && File.Exists(DatabaseFileNames.GetFiles(directory, DataFileSet).Data))
            {
                yield return name;
            }
        }
    }

    internal override SqlStorageProbe? ProbeStorage(string databaseName, bool catalog)
    {
        var files = DatabaseFileNames.GetFiles(DatabaseFileNames.GetDirectory(_rootPath, databaseName), GetFileSet(catalog));
        long journalLength = File.Exists(files.Journal) ? new FileInfo(files.Journal).Length : 0;
        long backupLength = File.Exists(files.Backup) ? new FileInfo(files.Backup).Length : 0;
        if (!File.Exists(files.Data))
        {
            if (!File.Exists(files.Journal) && !File.Exists(files.Backup)) { return null; }
            return new SqlStorageProbe(-1, [], [], []) { JournalLength = journalLength, BackupLength = backupLength };
        }
        using var data = new FileStream(files.Data, FileMode.Open, FileAccess.Read, FileShare.Read);
        bool hasSidecars = File.Exists(files.Journal) && File.Exists(files.Backup);
        byte[] bytes = new byte[(int)Math.Min(data.Length, 2L * Assimalign.Cohesion.Database.Storage.Units.Page.Size)];
        data.ReadExactly(bytes);
        return new SqlStorageProbe(data.Length, bytes, [], [], hasSidecars)
        {
            JournalLength = journalLength,
            BackupLength = backupLength,
            // Every file size uses Storage's lazy recovered read-only view (#1744).
            // The catalog gate cannot redo or truncate the original files.
            OpenReadOnly = () => OpenProbe(files.Data, files.Journal, files.Backup),
        };
    }

    private static SqlStorage OpenProbe(string dataPath, string journalPath, string backupPath)
    {
        var data = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Stream? journal = null;
        Stream? backup = null;
        try
        {
            journal = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            backup = new FileStream(backupPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return SqlStorage.Open(data, journal, backup, checkpointOnOpen: false);
        }
        catch
        {
            data.Dispose();
            journal?.Dispose();
            backup?.Dispose();
            throw;
        }
    }

    internal override SqlStorage RestartStorage(string databaseName, bool catalog)
    {
        // Whole-directory retries are handled by CheckCreation. Only a missing first
        // catalog header beside a claimed, initial two-page data image can reach here.
        if (!catalog) { throw RefuseCreation(databaseName, true); }
        string directory = DatabaseFileNames.GetDirectory(_rootPath, databaseName);
        DatabaseFileLease.WithFiles(databaseName, directory, lease =>
        {
            var data = DatabaseFileNames.GetFiles(string.Empty, DataFileSet);
            var target = DatabaseFileNames.GetFiles(string.Empty, DatabaseFileNames.CatalogFileSet);
            foreach (var key in lease.Names)
            {
                if (key != CreationFileName && key != data.Data && key != data.Journal && key != data.Backup
                    && key != target.Data && key != target.Journal && key != target.Backup)
                {
                    throw RefuseCreation(databaseName, true);
                }
            }
            var files = lease.RequireExclusive();
            if (!files.TryGetValue(CreationFileName, out var claim) || !HasSignature(claim)
                || !files.TryGetValue(data.Data, out var primary) || primary.Length != 2 * Page.Size
                || files.GetValueOrDefault(data.Journal)?.Length != 0 || files.GetValueOrDefault(data.Backup)?.Length != 0
                || files.GetValueOrDefault(target.Data)?.Length >= Page.Size
                || files.GetValueOrDefault(target.Journal)?.Length > 0 || files.GetValueOrDefault(target.Backup)?.Length > 0)
            {
                throw RefuseCreation(databaseName, true);
            }

            var image = new byte[2 * Page.Size];
            primary.ReadExactly(image);
            if (!SqlDatabaseEngine.IsEmptyDataProbe(databaseName, new SqlStorageProbe(image.Length, image, [], [])))
            {
                throw RefuseCreation(databaseName, true);
            }

            foreach (string key in new[] { target.Backup, target.Journal, target.Data })
            {
                if (files.TryGetValue(key, out var file)) { File.Delete(file.Name); }
            }
        });
        return CreateStorage(databaseName, catalog: true);
    }

    internal override bool IsCreationPending(string databaseName)
    {
        string path = CreationPath(databaseName);
        return File.Exists(path) && new FileInfo(path).Length == CreationSignature.Length
            && File.ReadAllText(path, Encoding.UTF8) == CreationSignature;
    }

    private void ClaimCreation(string databaseName)
    {
        if (IsCreationPending(databaseName)) { return; }
        using var claim = new FileStream(CreationPath(databaseName), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        claim.Write(Encoding.UTF8.GetBytes(CreationSignature));
        claim.Flush(flushToDisk: true);
    }

    internal override void CompleteCreation(string databaseName) => File.Delete(CreationPath(databaseName));

    private static bool HasSignature(FileStream claim)
    {
        if (claim.Length != CreationSignature.Length) { return false; }
        Span<byte> signature = stackalloc byte[CreationSignature.Length];
        claim.ReadExactly(signature);
        return Encoding.UTF8.GetString(signature) == CreationSignature;
    }

    private string CreationPath(string databaseName)
        => Path.Combine(DatabaseFileNames.GetDirectory(_rootPath, databaseName), CreationFileName);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.FileSystemSqlStorageStrategy value)
        {
            _ = value;
        }
    }
}
