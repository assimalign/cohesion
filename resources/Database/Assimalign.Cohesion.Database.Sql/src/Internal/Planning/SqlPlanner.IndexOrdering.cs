using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // Optional test observations; ordinary planning retains no counter state.
    internal static Action<SqlCatalogIndex>? OrderedIndexInspected { get; set; }
    internal static Action<bool>? OrderedPrecheck { get; set; }
    internal static Action? OrderedCandidatesStarted { get; set; }

    private SqlAccessPath SelectOrderedAccessPath(SqlCatalogTable table, SqlSelectExpression select,
        IReadOnlyList<SqlProjection> projections, IReadOnlyList<SqlBoundOrdering> ordering,
        SqlBoundExpression? where, SqlExpressionEvaluator evaluator)
    {
        if (SelectTextAccess(table, select, projections, ordering, where, evaluator) is { } text) { return text; }
        var original = SelectAccessPath(table, where, delayLists: ordering.Count == 0 || _subquerySlots.Count != 0);
        if (HasOuterAccessScope) { return SelectOuterAccess(table, original, where); }
        if (original is SqlIndexSeekPath { IsUniqueEquality: true } or SqlEmptyPath)
        { return original; }
        if (ordering.Count == 0 || _subquerySlots.Count != 0 || _queryScopes?.DeferQueryEvaluation == true ||
            ViewDefinitionBinding is not null || _inferringTableOutput && !_tableAsWithData || _commonTableState?.BindingUnused == true)
        { return original; }
        // Reject expressions even if constant folding happens to turn them into a column.
        // Aliases and ordinals may refer only to a pass-through output column.
        for (int i = 0; i < ordering.Count; i++)
        {
            if (ordering[i].Key is SqlBoundSlot slot)
            {
                int output = slot.Ordinal - table.Columns.Count;
                if ((uint)output >= (uint)projections.Count || projections[output].ColumnOrdinal is null) { return original; }
            }
            else if (ordering[i].Key is not SqlBoundColumn || (ordering is SqlDistinctOnOrdering distinct
                ? distinct.HasComputedColumn : UnwrapCollation(select.OrderBy[i].Expression) is not SqlColumnReferenceExpression))
            { return original; }
            int ordinal = OrderingOrdinal(ordering[i], table, projections);
            var metadata = table.Columns[ordinal];
            var collation = metadata.Collation ?? _catalog.DefaultCollation;
            if (metadata.Type.Type == DatabaseType.Json ||
                !ordering[i].Collation.IsFixed || ordering[i].Collation.Resolve(null) != collation)
            { return original; }
        }

        var indexes = ViewImageState is { } image ? image.Snapshot.GetIndexes(table.ObjectId) : _catalog.GetPlanningIndexes(table.ObjectId);
        if (indexes.Count == 0) { return original; }
        OrderedPrecheck?.Invoke(false);
        bool possible = false;
        for (int indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            OrderedIndexInspected?.Invoke(index);
            if (MatchOrderedIndex(table, index, original, projections, ordering, where, out _, out _, out _)) { possible = true; break; }
        }
        OrderedPrecheck?.Invoke(true);
        if (!possible) { return original; }
        foreach (var projection in select.Columns)
        { if (RequiresRuntimeEvaluation(projection.Expression, evaluator)) { return original; } }

        OrderedCandidatesStarted?.Invoke();
        List<SqlIndexSeekPath>? candidates = null;
        for (int indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            if (!MatchOrderedIndex(table, index, original, projections, ordering, where, out var seek, out var proof, out bool reverse)) { continue; }
            if (candidates is null)
            {
                candidates = original is SqlIndexSeekPath existing ? new(existing.Cost?.Alternatives ?? [existing]) : [];
            }
            candidates.RemoveAll(path => ReferenceEquals(path.Index, index));
            candidates.Add(new SqlOrderedIndexPath(index, seek?.Keys ?? SqlKeySet.All, reverse, proof));
        }
        if (candidates is null) { return original; }
        var ordered = candidates.Find(path => path is SqlOrderedIndexPath)!;
        ordered.Cost = new(candidates);
        return ordered;
    }

    private bool MatchOrderedIndex(SqlCatalogTable table, SqlCatalogIndex index, SqlAccessPath original,
        IReadOnlyList<SqlProjection> projections, IReadOnlyList<SqlBoundOrdering> ordering, SqlBoundExpression? where,
        out SqlIndexSeekPath? seek, out string? proof, out bool reverse)
    {
        seek = null; proof = null; reverse = false;
        if (index.Posting is not null) { return false; }
        if (original is SqlIndexSeekPath chosen)
        {
            if (ReferenceEquals(chosen.Index, index)) { seek = chosen; }
            else if (chosen.Cost is { } cost)
            {
                for (int i = 0; i < cost.Alternatives.Count; i++)
                { if (ReferenceEquals(cost.Alternatives[i].Index, index)) { seek = cost.Alternatives[i]; break; } }
            }
        }
        // Ordinary access has already performed the same strong implication proof,
        // including for an unbounded partial path. Reuse that membership proof.
        if (index.Predicate is not null)
        {
            if (seek is not SqlPartialIndexSeekPath partial) { return false; }
            proof = partial.Proof;
        }
        int equalityPrefix = seek?.Keys.FixedCount ?? 0;
        // An equality-bound leading component may be omitted from ORDER BY. The
        // remaining requested keys must be a contiguous prefix of the suffix.
        // PostgreSQL pathkeys.c:720-814 flips direction AND NULL placement together.
        for (int start = 0; start <= equalityPrefix && start + ordering.Count <= index.ColumnNames.Count; start++)
        {
            bool forward = true, backward = true;
            for (int i = 0; i < ordering.Count; i++)
            {
                var order = ordering[i];
                int ordinal = OrderingOrdinal(order, table, projections);
                if (!string.Equals(table.Columns[ordinal].Name, index.ColumnNames[start + i], StringComparison.OrdinalIgnoreCase))
                { forward = backward = false; break; }
                var keyOrder = index.KeyOrders[start + i];
                bool descending = ((int)keyOrder & 2) != 0, nullsFirst = ((int)keyOrder & 1) == 0;
                bool noNulls = start + i < equalityPrefix || !table.Columns[ordinal].IsNullable || SqlPredicateImplication.RejectsNull(where, ordinal) ||
                    index.Predicate is not null && SqlPredicateImplication.RejectsNull(
                        SqlPartialIndexPredicate.Bind(table, index, _catalog.DefaultCollation, _functions, _cancellationToken), ordinal);
                forward &= order.IsDescending == descending && (noNulls || order.NullsFirst == nullsFirst);
                backward &= order.IsDescending != descending && (noNulls || order.NullsFirst != nullsFirst);
            }
            if (forward || backward) { reverse = backward; return true; }
        }
        reverse = false;
        return false;
    }

    private static int OrderingOrdinal(SqlBoundOrdering order, SqlCatalogTable table, IReadOnlyList<SqlProjection> projections)
        => order.Key is SqlBoundColumn column ? column.Ordinal
            : projections[((SqlBoundSlot)order.Key).Ordinal - table.Columns.Count].ColumnOrdinal!.Value;
}
