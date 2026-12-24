using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private void UseTruncateSnapshot(TransactionSnapshot? snapshot, SqlBoundTableCache? definitions)
    {
        if (ViewImageState is not null || snapshot is null) { return; }
        var retired = definitions?.RetiredImage;
        var retained = _catalog.CaptureTruncateReadSnapshot(snapshot, retired);
        // A failed planning pass may have captured a system relation after publication.
        // Only a snapshot supplied at BEGIN takes precedence over the bindings' image.
        if (retired is not null && _statementMetrics is { } metrics &&
            (metrics.CatalogSnapshot is null || metrics.CatalogSnapshotCaptures != 0))
        { metrics.CatalogSnapshot = retired; }
        if (retained is null) { return; }
        var directory = GetViewImageDirectory();
        lock (directory.Sync)
        {
            ViewImageState = FindViewImage(directory, retained,
                () => new SqlBindingEntry<SqlFunctionEnvironment>(new SqlFunctionEnvironment(_functions.Catalog, _functions.Database, _functions.Types)));
        }
    }
}
