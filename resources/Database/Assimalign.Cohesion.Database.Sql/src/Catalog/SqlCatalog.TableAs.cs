using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Catalog;

public sealed partial class SqlCatalog
{
    // Engine-local entry point: reserve a new identity and its kind-14 abandonment
    // intent atomically. The caller's statement epoch protects the build from reclamation.
    internal ValueTask<SqlCatalogTable?> ReserveTableAsAsync(string schema, string name,
        IReadOnlyList<SqlCatalogColumn> columns, string? owningSchema, SqlCatalogScriptPublication? publication,
        bool ifNotExists, CancellationToken cancellationToken)
    {
        _storage.Interlock.ThrowIfWriteNested();
        lock (_sync)
        {
            ThrowIfOffline();
            cancellationToken.ThrowIfCancellationRequested();
            if (ifNotExists && _tables.ContainsKey((schema, name))) { return ValueTask.FromResult<SqlCatalogTable?>(null); }
            // Catalog mutations complete synchronously under the monitor, including their
            // storage commit. Keep the conditional check and reservation in that same lock.
            return ValueTask.FromResult<SqlCatalogTable?>(ReserveTableCoreAsync(schema, name, columns, [], [],
                owningSchema is null ? DatabaseObjectOwner.Adhoc : DatabaseObjectOwner.Schema, owningSchema,
                cancellationToken, publication, prepareOwner: true).GetAwaiter().GetResult());
        }
    }

    // A failed or losing build can no longer publish. Keep its durable intent discoverable
    // until reclamation finishes, just as it is after reopen. This volatile cleanup also
    // runs when storage is offline; it must not replace the original failure.
    internal void AbandonTableAs(ulong objectId)
    {
        lock (_sync)
        {
            var retiring = _retiringIndexOwners.Add(objectId);
            _preparedTruncateOwners.Remove(objectId);
            System.Threading.Volatile.Write(ref _retiringIndexOwners, retiring);
        }
        EndIndexBuild(objectId, false);
        IndexReclamationRequested?.Invoke();
    }

    internal ValueTask<bool> PublishTableAsAsync(SqlCatalogTable table, bool ifNotExists,
        SqlCatalogScriptPublication? publication, CancellationToken cancellationToken)
    {
        _storage.Interlock.ThrowIfWriteNested();
        lock (_sync)
        {
            ThrowIfOffline();
            cancellationToken.ThrowIfCancellationRequested();
            if (ifNotExists && _tables.ContainsKey((table.Schema, table.Name))) { return ValueTask.FromResult(false); }
            PublishTableCoreAsync(table, [], [], false, cancellationToken, publication).GetAwaiter().GetResult();
            return ValueTask.FromResult(true);
        }
    }
}
