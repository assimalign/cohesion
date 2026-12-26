using System.Collections.Generic;
using System.Globalization;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// Owns the three streams of a database, either on disk under its lower-case storage
/// name or in memory. The header retains the name's display spelling.
/// </summary>
internal abstract class KeyValueStorageStrategy
{
    internal const string DataFileSet = "keyvalue";

    /// <summary>
    /// Claims the database name and initializes its files.
    /// </summary>
    public abstract KeyValueStorage CreateStorage(string databaseName);

    /// <summary>
    /// Opens the database with checkpointing deferred until the coordinator finishes recovery.
    /// </summary>
    /// <param name="databaseName">The database name, in any spelling.</param>
    /// <param name="resume">Only the create path of a declaration may complete bootstrap.</param>
    /// <param name="cancellationToken">Observed while the journal is read and replayed.</param>
    /// <returns>The opened storage.</returns>
    public abstract KeyValueStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops the database and its files.
    /// </summary>
    public abstract void DropStorage(string databaseName);

    /// <summary>
    /// Reports whether the database's data file exists.
    /// </summary>
    public abstract bool StorageExists(string databaseName);

    internal abstract IEnumerable<DatabaseName> GetDatabaseNames();

    // The recovered pages are checked before recovery writes them, so a refused database keeps its files.
    internal static KeyValueStorage OpenExisting(string name, StorageStream data, StorageStream journal,
        StorageStream backup, StorageCommitDurability? durability, bool resume, CancellationToken cancellationToken)
    {
        if (resume && DatabaseCreation.IsComplete(data))
        {
            // Two header slots answer a declared create of an existing database. The journal is not read.
            throw DatabaseException.CreateEngineFailure("CK03001",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.EngineCreateDatabaseFilesDatabase, name));
        }
        return KeyValueStorage.Open(data, journal, backup, checkpointOnOpen: false, durability, cancellationToken,
            storage => KeyValueCreation.Validate(name, storage, data, resume));
    }
}
