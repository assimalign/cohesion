using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database;

namespace Assimalign.Cohesion.Database.Sql.Internal;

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

    /// <summary>
    /// Resolves the root once so every operation uses the directory the engine prepared.
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="rootPath"/> is null.</exception>
    /// <exception cref="System.ArgumentException">The root is empty, blank or contains an invalid character.</exception>
    /// <exception cref="PathTooLongException">The absolute path exceeds the system limit.</exception>
    /// <exception cref="System.NotSupportedException">The path has an unsupported format.</exception>
    internal FileSystemSqlStorageStrategy(string rootPath, StorageCommitDurability? durability = null)
    {
        _rootPath = Path.GetFullPath(rootPath);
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
        DatabaseFiles.Open(databaseName, directory, DataFileSet, create: true, readOnly: false,
            out var data, out var journal, out var backup);
        try
        {
            return SqlStorage.Create(data, journal, backup, databaseName, _durability);
        }
        catch
        {
            backup.Dispose();
            journal.Dispose();
            data.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public override SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
    {
        var directory = DatabaseFileNames.GetDirectory(_rootPath, databaseName);
        var files = DatabaseFileNames.GetFiles(directory, DataFileSet);

        if (!DatabaseFileLease.FileExists(databaseName, files.Data))
        {
            throw DatabaseException.CreateEngineFailure("CK06005", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlStorageStrategyOpenStorageDatabase, databaseName));
        }

        if (!DatabaseFileLease.FileExists(databaseName, files.Journal) ||
            !DatabaseFileLease.FileExists(databaseName, files.Backup))
        {
            throw RefuseInterruptedCreation(databaseName, preserve: true);
        }

        DatabaseFiles.Open(databaseName, directory, DataFileSet, create: false, readOnly: false,
            out var data, out var journal, out var backup);
        try
        {
            // Defer the open-time checkpoint: the engine's transaction coordinator
            // analyzes the recovered journal before checkpoint truncates its records.
            return OpenExisting(databaseName, data, journal, backup, _durability, resume, cancellationToken);
        }
        catch
        {
            backup.Dispose();
            journal.Dispose();
            data.Dispose();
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
        => DatabaseFileLease.FindDatabases(_rootPath, DataFileSet).Select(name => (DatabaseName)name);

    internal void CheckCreation(string name, bool create, bool declared)
    {
        string directory = DatabaseFileNames.GetDirectory(_rootPath, name);
        DatabaseCreation.CheckFiles(name, directory, DataFileSet, create,
            declared, unfinishedGeneration: 1, RefuseInterruptedCreation);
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
