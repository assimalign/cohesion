using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> ReadOuterSeek(SqlCatalogTable table,
        SqlOuterSeekPath path, SqlSubqueryValues? frame, SqlStatementContext statement, CancellationToken token)
        => ResolveOuterSeek(table, path, frame, token) switch
        {
            null => [],
            SqlIndexSeekPath seek when TryResolveSeekTree(table, seek.Index, out var tree) => SeekRows(table, seek, tree, statement, token),
            _ => Scan(table, statement, token),
        };

    /// <summary>
    /// Computes the key from the enclosing rows. Null means that no row equals it. A key that fails, or
    /// text that no comparison accepts, gives the path without the key: the residual predicate reports the
    /// failure if a row reaches it.
    /// </summary>
    private SqlAccessPath? ResolveOuterSeek(SqlCatalogTable table, SqlOuterSeekPath path, SqlSubqueryValues? frame, CancellationToken token)
    {
        var evaluator = ExecutionEvaluator(frame, token);
        var ordinals = _definitions.Get(table, token).GetKey(path.Index.ColumnNames).Ordinals;
        var values = new object?[path.Keys.Count];
        for (int i = 0; i < values.Length; i++)
        {
            object? value;
            try { value = evaluator.Evaluate(path.Keys[i], []); }
            catch (DatabaseException) { return path.Fallback; }
            if (value is null) { return null; }
            if (value is string or SqlCharacter && !IsValidText(value, token)) { return path.Fallback; }
            if (ProbeValue(value, table.Columns[ordinals[i]]) is not { } probe) { return null; }
            values[i] = probe;
        }
        return new SqlIndexSeekPath(path.Index, values, null, null);
    }
}
