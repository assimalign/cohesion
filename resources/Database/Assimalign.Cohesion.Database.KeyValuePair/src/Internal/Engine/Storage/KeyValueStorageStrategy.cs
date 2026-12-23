using System.Collections.Generic;

using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;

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
    /// <returns>The opened storage.</returns>
    public abstract KeyValueStorage OpenStorage(string databaseName, bool resume = false);

    /// <summary>
    /// Drops the database and its files.
    /// </summary>
    public abstract void DropStorage(string databaseName);

    /// <summary>
    /// Reports whether the database's data file exists.
    /// </summary>
    public abstract bool StorageExists(string databaseName);

    internal abstract IEnumerable<DatabaseName> GetDatabaseNames();

    // Both passes use the same handles. A probe is needed only if replay may change
    // pages or a generation-one header may belong to an unfinished creation.
    internal static KeyValueStorage OpenExisting(string name, StorageStream data, StorageStream journal,
        StorageStream backup, StorageCommitDurability? durability, bool resume)
    {
        if (resume || DatabaseCreation.NeedsValidation(data) || StorageRecoveryJournal.RequiresRecovery(journal, data.Length))
        {
            using var view = KeyValueStorage.Open(DatabaseCreation.Borrow(data), DatabaseCreation.Borrow(journal),
                DatabaseCreation.Borrow(backup), checkpointOnOpen: false);
            KeyValueCreation.Validate(name, view, data, resume);
        }
        return KeyValueStorage.Open(data, journal, backup, checkpointOnOpen: false, durability);
    }
}
