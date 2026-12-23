using System.Collections.Generic;
using System.IO;
using Assimalign.Cohesion.Database;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Storage;

/// <summary>
/// File-based storage strategy: each database is one directory under the root path, named for its
/// lower-case storage name, holding <c>keyvalue.dat</c>, <c>keyvalue.log</c> and <c>keyvalue.bak</c>.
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

    /// <inheritdoc />
    public override KeyValueStorage CreateStorage(string databaseName)
    {
        var directory = DatabaseFileNames.GetDirectory(_rootPath, databaseName);

        if (DatabaseFileLease.DirectoryExists(databaseName, directory))
        {
            bool exists = DatabaseFileLease.FileExists(databaseName, DatabaseFileNames.GetFiles(directory, DataFileSet).Data);
            string message = exists
                ? string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.FileStorageAlreadyExists, databaseName)
                : DatabaseFileNames.GetLeftoverRefusal(databaseName, directory);
            throw DatabaseException.CreateEngineFailure(exists ? "CK03001" : "CK06004", message);
        }

        Directory.CreateDirectory(directory);
        var files = DatabaseFileNames.GetFiles(directory, DataFileSet);

        var dataStream = StorageStream.FromFile(files.Data, FileMode.CreateNew, FileShare.Read);

        StorageStream? journalStream = null;
        StorageStream? backupStream = null;
        try
        {
            journalStream = StorageStream.FromFile(files.Journal, FileMode.CreateNew, FileShare.Read);
            backupStream = StorageStream.FromFile(files.Backup, FileMode.CreateNew, FileShare.Read);

            return KeyValueStorage.Create(dataStream, journalStream, backupStream, databaseName, _durability);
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
    public override KeyValueStorage OpenStorage(string databaseName, bool resume = false)
    {
        var files = DatabaseFileNames.GetFiles(DatabaseFileNames.GetDirectory(_rootPath, databaseName), DataFileSet);

        if (!DatabaseFileLease.FileExists(databaseName, files.Data))
        {
            throw DatabaseException.CreateEngineFailure("CK06005", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageStrategyOpenStorageDatabase, databaseName));
        }

        if (!DatabaseFileLease.FileExists(databaseName, files.Journal) ||
            !DatabaseFileLease.FileExists(databaseName, files.Backup))
        {
            throw RefuseInterruptedCreation(databaseName, preserve: true);
        }
        var dataStream = StorageStream.FromFile(files.Data, FileMode.Open, FileShare.Read);

        StorageStream? journalStream = null;
        StorageStream? backupStream = null;
        try
        {
            journalStream = StorageStream.FromFile(files.Journal, FileMode.Open, FileShare.Read);
            backupStream = StorageStream.FromFile(files.Backup, FileMode.Open, FileShare.Read);

            // Defer the open-time checkpoint: the engine's transaction coordinator
            // analyzes the recovered journal before checkpoint truncates its records.
            return OpenExisting(databaseName, dataStream, journalStream, backupStream, _durability, resume);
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
    public override bool StorageExists(string databaseName)
        => DatabaseFileLease.FileExists(databaseName, DatabaseFileNames.GetFiles(DatabaseFileNames.GetDirectory(_rootPath, databaseName), DataFileSet).Data);

    internal override IEnumerable<DatabaseName> GetDatabaseNames()
    {
        foreach (string directory in Directory.EnumerateDirectories(_rootPath))
        {
            string name = Path.GetFileName(directory);
            if (DatabaseFileNames.IsStorageName(name) && DatabaseFileLease.FileExists(name, DatabaseFileNames.GetFiles(directory, DataFileSet).Data))
            {
                yield return name;
            }
        }
    }

    internal void CheckCreation(string name, bool create, IReadOnlyList<DatabaseName> declarations)
    {
        string directory = DatabaseFileNames.GetDirectory(_rootPath, name);
        DatabaseCreation.CheckFiles(name, directory, DataFileSet, create,
            DatabaseDeclarations.TryFind(declarations, name, out _), unfinishedGeneration: 1, RefuseInterruptedCreation, reportMissingPrimary: true);
    }

    private static DatabaseException RefuseInterruptedCreation(string name, bool preserve)
        => DatabaseException.CreateEngineFailure(preserve ? "CV06104" : "CV06106",
            string.Format(System.Globalization.CultureInfo.CurrentCulture,
                preserve ? ErrorMessages.CreationSidecarMissing : ErrorMessages.DatabaseBootstrapIncomplete, name));

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.FileSystemKeyValueStorageStrategy value)
        {
            _ = value;
        }
    }
}
