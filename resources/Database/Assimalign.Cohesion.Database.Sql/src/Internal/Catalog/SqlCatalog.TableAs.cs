using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlCatalog
{
    // Engine-local entry point: reserve a new identity and its kind-14 abandonment
    // intent atomically. The caller's statement epoch protects the build from reclamation.
    internal ValueTask<SqlCatalogTable?> ReserveTableAsAsync(string schema, string name,
        IReadOnlyList<SqlCatalogColumn> columns, string? owningSchema, SqlCatalogScriptPublication? publication,
        bool ifNotExists, CancellationToken cancellationToken)
        => WriteAsync(() => ReserveTableCoreAttempt(schema, name, columns, [], [],
            owningSchema is null ? DatabaseObjectOwner.Adhoc : DatabaseObjectOwner.Schema, owningSchema,
            cancellationToken, publication, prepareOwner: true, awaitDurability: true, ifNotExists), cancellationToken);

    // A failed or losing build can no longer publish. Keep its durable intent discoverable
    // until reclamation finishes, just as it is after reopen. This volatile cleanup also
    // runs when storage is offline; it must not replace the original failure.
    internal void AbandonTableAs(ulong objectId)
    {
        lock (Writer())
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
        => PublishStatementTableAsync(table, [], [], replaceExisting: false, publication, ifNotExists, cancellationToken);
}
