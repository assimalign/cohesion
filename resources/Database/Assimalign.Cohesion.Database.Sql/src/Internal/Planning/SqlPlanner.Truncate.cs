using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private void UseTruncateSnapshot(TransactionSnapshot? snapshot)
    {
        if (ViewImageState is not null || snapshot is null) { return; }
        var retained = _catalog.CaptureTruncateReadSnapshot(snapshot);
        if (retained is null && _functions.Types.EnumBinding is { } binding)
        {
            retained = _catalog.RetiredEnumImage(binding);
            if (retained is not null && _statementMetrics is { } metrics) { metrics.CatalogSnapshot ??= retained; }
        }
        if (retained is null) { return; }
        var directory = GetViewImageDirectory();
        lock (directory.Sync)
        {
            ViewImageState = FindViewImage(directory, retained,
                () => new SqlBindingEntry<SqlFunctionEnvironment>(new SqlFunctionEnvironment(_functions.Catalog, _functions.Database, _functions.Types)));
        }
    }
}
