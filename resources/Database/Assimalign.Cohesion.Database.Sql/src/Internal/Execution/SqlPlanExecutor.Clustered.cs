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
    private SqlCatalogIndex RequireReplacement(SqlCatalogTable table, SqlCreateIndexPlan plan,
        SqlStatementContext statement)
    {
        if (!_catalog.TryGetIndex(table.ObjectId, plan.IndexName, out var old))
        {
            throw new SqlExecutionException(SqlExecutionException.UndefinedObjectCode,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExecutionIndexMissing,
                    plan.IndexName, table.Schema, table.Name));
        }
        EnsureCanChange(old.Owner, old.Name, old.OwningSchema, "DROP INDEX", statement);
        if (old.IsClustered && plan.IsClustered is null)
        {
            throw new SqlExecutionException("CS03100", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ClusteringWordRequired, old.Name, table.Schema, table.Name));
        }
        bool unconditional = plan.IsUnique && plan.PartialIndex is null;
        if (old.IsPrimaryKey && (!unconditional || plan.IncludedColumns.Count != 0 ||
            !old.ColumnNames.SequenceEqual(plan.ColumnNames, StringComparer.OrdinalIgnoreCase) ||
            !old.KeyOrders.SequenceEqual(plan.KeyOrders)))
        {
            throw new SqlExecutionException("CS03099", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.PrimaryKeyReplacement, old.Name, table.Schema, table.Name));
        }
        if (old.IsUnique && old.Predicate is null &&
            (!unconditional || !SameConstraintColumns(old.ColumnNames, plan.ColumnNames)))
        {
            EnsureNotReferenced(table, old);
        }
        return old;
    }

    private static void RequireFirst(SqlCatalogTable table, SqlCatalogIndex? existing)
    {
        if (existing is not null)
        {
            throw new SqlExecutionException("CS03098", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ClusteredIndexExists, table.Schema, table.Name, existing.Name));
        }
    }

    private void CheckClustering(SqlCatalogTable table, string operation, SqlStatementContext statement,
        SqlCatalogIndex? removed = null)
    {
        EnsureCanChange(table.Owner, table.Name, table.OwningSchema, operation, statement);
        if (removed?.IsClustered != true) { RequireFirst(table, table.ClusteredIndex); }
    }

    private async Task ChangeClusteringAsync(SqlCatalogTable previous, SqlCatalogTable definition,
        IReadOnlyList<SqlCatalogIndex>? added, SqlCatalogIndex? removed, string operation,
        SqlStatementContext statement, CancellationToken token, bool createIndex = false)
    {
        // ADD has checked the old owner before validating defaults, references and existing rows.
        if (createIndex && added![0].IsClustered) { CheckClustering(previous, operation, statement, removed); }
        else if (removed is not null)
        { EnsureCanChange(previous.Owner, previous.Name, previous.OwningSchema, operation, statement); }
        var grants = await LockOwnedSequencesAsync([previous], statement, token).ConfigureAwait(false);
        VerifyOwnedSequences([previous], grants, statement);
        string target = createIndex || removed is not null
            ? SqlObjectIdentity.Index(previous.Schema, previous.Name, removed?.Name ?? added![0].Name)
            : SqlObjectIdentity.Table(previous.Schema, previous.Name);

        // A logical ADD COLUMN has validated its frozen missing value on the wider layout.
        // Materialize that tail when the new constraint also changes storage.
        Func<object?[], object?[]>? transform = null;
        if (definition.Columns.Count > previous.Columns.Count)
        {
            var missing = _definitions.Get(definition, token).MissingValues[^1];
            transform = values => [.. values, missing is null ? null : DefaultValue(missing, token)];
        }
        await ReplaceTableStorageAsync([previous], null,
            (_, id) => new SqlCatalogTable(id, definition.Schema, definition.Name, definition.Columns,
                removed?.IsPrimaryKey == true && added is null ? [] : definition.PrimaryKeyColumns,
                definition.Owner, definition.OwningSchema, definition.Constraints),
            transform, true, false, target, statement, token, definitionChange: true, additionalIndexes: added,
            removedIndex: removed, createsIndex: createIndex && removed is null).ConfigureAwait(false);
    }
}
