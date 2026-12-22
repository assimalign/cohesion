using System.Collections.Generic;
using System.IO;
using Assimalign.Cohesion.Database;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

/// <summary>
/// File-based storage strategy: each database is one directory under the root path, named for its
/// lower-case storage name (<see cref="DatabaseFileNames"/>), holding its data file set
/// (<c>keyvalue.dat</c>, <c>keyvalue.log</c>, <c>keyvalue.bak</c>) and its catalog file set (<c>catalog.dat</c>,
/// <c>catalog.log</c>, <c>catalog.bak</c>).
/// </summary>
/// <remarks>
/// Every member maps the name it is given through the one shared mapping, so every spelling of a
/// name reaches the same directory on a case-sensitive file system too (#1392): before it, a
/// database created as <c>sales</c> and opened as <c>SALES</c> on Linux was not found, and the
/// engine's open-or-create made a second, empty database.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("FileSystemKeyValueStorageStrategy")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.FileSystemKeyValueStorageStrategy.DebugView))]
internal sealed class FileSystemKeyValueStorageStrategy : KeyValueStorageStrategy
{
    private readonly string _rootPath;
    private readonly StorageCommitDurability? _durability;

    internal FileSystemKeyValueStorageStrategy(string rootPath, StorageCommitDurability? durability = null)
    {
        _rootPath = rootPath;
        _durability = durability;
    }

    internal override bool RequiresRecovery(string databaseName, bool catalog)
        => DatabaseRecoveryPreflight.Required(DatabaseFileNames.GetDirectory(_rootPath, databaseName), null, databaseName, GetFileSet(catalog));

    /// <inheritdoc />
    public override KeyValueStorage CreateStorage(string databaseName, bool catalog)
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

            return KeyValueStorage.Create(dataStream, journalStream, backupStream, GetLabel(databaseName, catalog), _durability);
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
    public override KeyValueStorage OpenStorage(string databaseName, bool catalog, bool readOnly = false)
    {
        var files = DatabaseFileNames.GetFiles(DatabaseFileNames.GetDirectory(_rootPath, databaseName), GetFileSet(catalog));

        if (!File.Exists(files.Data))
        {
            throw DatabaseException.CreateEngineFailure("CK06005", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageStrategyOpenStorageDatabase, GetLabel(databaseName, catalog)));
        }

        var catalogFiles = DatabaseFileNames.GetFiles(DatabaseFileNames.GetDirectory(_rootPath, databaseName), GetFileSet(catalog: true));
        if (!File.Exists(files.Journal) || !File.Exists(files.Backup)
            || (!catalog && (!File.Exists(catalogFiles.Data) || !File.Exists(catalogFiles.Journal) || !File.Exists(catalogFiles.Backup))))
        {
            throw RefuseInterruptedCreation(databaseName, preserve: true);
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
            return KeyValueStorage.Open(dataStream, journalStream, backupStream, checkpointOnOpen: false, readOnly ? null : _durability);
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

    // Check both sets before opening either. A missing catalog beside complete data may hold
    // the only copy of the index metadata, even if no user rows have been written.
    internal void CheckCreation(string name, bool create, IReadOnlyList<DatabaseName> declarations)
    {
        string directory = DatabaseFileNames.GetDirectory(_rootPath, name);
        DatabaseCreation.CheckFiles(name, directory, DataFileSet, create,
            DatabaseDeclarations.TryFind(declarations, name, out _), RefuseInterruptedCreation, hasCatalog: true);
        if (!Directory.Exists(directory)) { return; } // A declared create is restarting.

        var catalog = DatabaseFileNames.GetFiles(directory, DatabaseFileNames.CatalogFileSet);
        if (!File.Exists(catalog.Data) || new FileInfo(catalog.Data).Length <= Page.Size)
        {
            throw DatabaseException.CreateEngineFailure("CV06106",
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseCatalogMissing, name));
        }
        if (!File.Exists(catalog.Journal) || !File.Exists(catalog.Backup))
        {
            throw RefuseInterruptedCreation(name, preserve: true);
        }
    }

    private static DatabaseException RefuseInterruptedCreation(string name, bool preserve)
        => DatabaseException.CreateEngineFailure(preserve ? "CV06104" : "CV06106",
            string.Format(System.Globalization.CultureInfo.CurrentCulture,
                preserve ? ErrorMessages.CreationSidecarMissing : ErrorMessages.DatabaseCreationIncomplete, name));

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.FileSystemKeyValueStorageStrategy value)
        {
            _ = value;
        }
    }
}
