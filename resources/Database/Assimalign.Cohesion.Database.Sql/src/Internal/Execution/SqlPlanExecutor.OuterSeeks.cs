using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> ReadOuterSeek(SqlRelationSource source,
        SqlOuterSeekPath path, SqlSubqueryValues? frame, SqlStatementContext statement, CancellationToken token, bool target = false)
        => ResolveOuterSeek(source.Table!, path, frame, token) switch
        {
            null => [],
            SqlIndexSeekPath seek when TryResolveSeekTree(source.Table!, seek.Index, out var tree) => SeekRows(source, seek, tree, statement, token, target: target),
            _ => Scan(source, statement, token, target: target),
        };

    /// <summary>
    /// Computes the key from the enclosing rows. Null means that no row equals it. A key that fails, or
    /// text that no comparison accepts, gives the path without the key: the residual predicate reports the
    /// failure if a row reaches it. A seek on the constants of the subquery also takes the place of a key that has more entries.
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
        var seek = new SqlIndexSeekPath(path.Index, values);
        return !path.IsUniqueKey && path.Fallback is SqlIndexSeekPath constant &&
            EstimateEntries(table, seek, token) > (constant.Cost?.Estimate is { } known ? known.Count : EstimateEntries(table, constant, token))
            ? constant : seek;
    }

    // A few pages of the tree tell the size of any range, so a run can afford this. An index that is gone has no size.
    private long EstimateEntries(SqlCatalogTable table, SqlIndexSeekPath seek, CancellationToken token)
    {
        if (!TryResolveSeekTree(table, seek.Index, out var tree)) { return 0; }
        var ordinals = _definitions.Get(table, token).GetKey(seek.Index.ColumnNames).Ordinals;
        long rows = 0;
        int samples = System.Math.Min(16, seek.Keys.Count);
        for (int i = 0; i < samples; i++)
        {
            token.ThrowIfCancellationRequested();
            rows += tree.EstimateRange(BuildSeekRange(table, seek, ordinals, Sample(i, seek.Keys.Count)));
        }
        return rows * seek.Keys.Count / samples;
    }
}
