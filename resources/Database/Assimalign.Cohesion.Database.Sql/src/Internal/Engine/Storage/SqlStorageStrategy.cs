using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Owns the three streams of a database, either on disk under its lower-case storage
/// name or in memory. The header retains the name's display spelling.
/// </summary>
internal abstract class SqlStorageStrategy
{
    internal const string DataFileSet = "sql";

    /// <summary>
    /// Claims the database name and initializes its files.
    /// </summary>
    public abstract SqlStorage CreateStorage(string databaseName);

    /// <summary>
    /// Opens the database with checkpointing deferred until the coordinator finishes recovery.
    /// </summary>
    /// <param name="databaseName">The database name, in any spelling.</param>
    /// <param name="resume">Only the create path of a declaration may complete bootstrap.</param>
    /// <param name="cancellationToken">Cancels preflight and replay.</param>
    /// <returns>The opened storage.</returns>
    public abstract SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default);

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
    internal static SqlStorage OpenExisting(string name, StorageStream data, StorageStream journal,
        StorageStream backup, StorageCommitDurability? durability, bool resume, CancellationToken cancellationToken = default)
    {
        if (resume || DatabaseCreation.NeedsValidation(data) || StorageRecoveryJournal.RequiresRecovery(journal, data.Length, cancellationToken))
        {
            using var view = SqlStorage.Open(DatabaseCreation.Borrow(data), DatabaseCreation.Borrow(journal),
                DatabaseCreation.Borrow(backup), checkpointOnOpen: false, null, cancellationToken);
            SqlCreation.Validate(name, view, data, resume);
        }
        return SqlStorage.Open(data, journal, backup, checkpointOnOpen: false, durability, cancellationToken);
    }
}
