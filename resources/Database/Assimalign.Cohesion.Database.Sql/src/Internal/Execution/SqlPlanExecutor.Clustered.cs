using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private static SqlExecutionException StorageChange(SqlCatalogTable table, string operation, bool hasRows)
        => new("CS03097", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ClusteredStorageChange,
            operation, table.Schema, table.Name, hasRows ? ErrorMessages.ClusteredHasRows : ErrorMessages.ClusteredDifferentIndex));

    // The exclusive table grant drains all writers. A fixed statement snapshot may
    // still see deleted rows or miss the last insert that committed before the grant.
    private void RequireEmpty(SqlCatalogTable table, string operation, SqlStatementContext statement, CancellationToken token)
    {
        if (Scan(new(table), statement, token, ConstraintCurrentSnapshot(statement)).Any())
        { throw StorageChange(table, operation, hasRows: true); }
    }

    private static void RequireFirst(SqlCatalogTable table, SqlCatalogIndex? existing)
    {
        if (existing is not null)
        {
            throw new SqlExecutionException("CS03098", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ClusteredIndexExists, table.Schema, table.Name, existing.Name));
        }
    }

    private void CheckClustering(SqlCatalogTable table, string operation, SqlStatementContext statement, CancellationToken token)
    {
        EnsureCanChange(table.Owner, table.Name, table.OwningSchema, operation, statement);
        RequireFirst(table, table.ClusteredIndex);
        if (_catalog.GetIndexes(table.ObjectId).Any(index => index.Posting is not null))
        { throw StorageChange(table, operation, hasRows: false); }
        RequireEmpty(table, operation, statement, token);
    }

    private async Task ChangeClusteringAsync(SqlCatalogTable previous, SqlCatalogTable definition,
        IReadOnlyList<SqlCatalogIndex>? added, SqlCatalogIndex? removed, string operation,
        SqlStatementContext statement, CancellationToken token, bool createIndex = false)
    {
        // ADD has already checked the old owner under this grant, before
        // validating defaults, references and any existing rows.
        if (createIndex) { CheckClustering(previous, operation, statement, token); }
        if (removed is not null)
        {
            EnsureCanChange(previous.Owner, previous.Name, previous.OwningSchema, operation, statement);
            RequireEmpty(previous, operation, statement, token);
        }
        var grants = await LockOwnedSequencesAsync([previous], statement, token).ConfigureAwait(false);
        VerifyOwnedSequences([previous], grants, statement);
        string target = createIndex || removed is not null
            ? SqlObjectIdentity.Index(previous.Schema, previous.Name, removed?.Name ?? added![0].Name)
            : SqlObjectIdentity.Table(previous.Schema, previous.Name);
        await ReplaceTableStorageAsync([previous], null,
            (_, id) => new SqlCatalogTable(id, definition.Schema, definition.Name, definition.Columns,
                removed?.IsPrimaryKey == true ? [] : definition.PrimaryKeyColumns, definition.Owner,
                definition.OwningSchema, definition.Constraints, definition.DroppedColumnOrdinals),
            null, false, false, target, statement, token, definitionChange: true, additionalIndexes: added,
            removedIndex: removed, createsIndex: createIndex).ConfigureAwait(false);
    }
}
