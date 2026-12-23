using System.Collections.Generic;
using System.IO;
using System.Threading;
using Assimalign.Cohesion.Database;

namespace Assimalign.Cohesion.Database.Sql.Internal;

using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;

/// <summary>
/// File-based storage strategy: each database is one directory under the root path, named for its
/// lower-case storage name, holding <c>sql.dat</c>, <c>sql.log</c> and <c>sql.bak</c>.
/// </summary>
/// <remarks>
/// Every member maps the name it is given through the one shared mapping, so every spelling of a
/// name reaches the same directory on a case-sensitive file system too.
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

    /// <inheritdoc />
    public override SqlStorage CreateStorage(string databaseName)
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

            return SqlStorage.Create(dataStream, journalStream, backupStream, databaseName, _durability);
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
    public override SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
    {
        var files = DatabaseFileNames.GetFiles(DatabaseFileNames.GetDirectory(_rootPath, databaseName), DataFileSet);

        if (!DatabaseFileLease.FileExists(databaseName, files.Data))
        {
            throw DatabaseException.CreateEngineFailure("CK06005", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlStorageStrategyOpenStorageDatabase, databaseName));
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
            return OpenExisting(databaseName, dataStream, journalStream, backupStream, _durability, resume, cancellationToken);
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

    internal void CheckCreation(string name, bool create, bool declared)
    {
        string directory = DatabaseFileNames.GetDirectory(_rootPath, name);
        DatabaseCreation.CheckFiles(name, directory, DataFileSet, create,
            declared, unfinishedGeneration: 1, RefuseInterruptedCreation, reportMissingPrimary: true);
    }

    private static DatabaseException RefuseInterruptedCreation(string name, bool preserve)
        => new SqlDataStorageFormatException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
            preserve ? ErrorMessages.CreationSidecarMissing : ErrorMessages.DatabaseBootstrapIncomplete, name), "CS03401");

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.FileSystemSqlStorageStrategy value)
        {
            _ = value;
        }
    }
}
