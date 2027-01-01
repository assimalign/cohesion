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
        var original = SelectAccessPath(table, where, delayLists: ordering.Count == 0);
        if (HasOuterAccessScope) { return SelectOuterAccess(table, original, where); }
        if (original is SqlIndexSeekPath { IsUniqueEquality: true } or SqlEmptyPath)
        { return original; }
        if (ordering.Count == 0 || _catalog.DisableReadOrder ||
            (_subquerySlots.Count != 0 && (ordering is SqlDistinctOnOrdering || select.Locking is not null)) || _queryScopes?.DeferQueryEvaluation == true ||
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

        foreach (var projection in select.Columns)
        { if (RequiresRuntimeEvaluation(projection.Expression, evaluator)) { return original; } }

        return OrderCandidates(table, original, projections, ordering, where);
    }

    // Independent lists can supply new ranges after the subqueries have run.
    internal SqlAccessPath OrderCandidates(SqlCatalogTable table, SqlAccessPath original,
        IReadOnlyList<SqlProjection> projections, IReadOnlyList<SqlBoundOrdering> ordering, SqlBoundExpression? where)
    {
        var indexes = ViewImageState is { } image ? image.Snapshot.GetIndexes(table.ObjectId) : _catalog.GetPlanningIndexes(table.ObjectId);
        if (indexes.Count == 0) { return original; }
        var facts = new SqlReadOrder(_catalog, table, null, where, projections, ordering, access: original);
        OrderedPrecheck?.Invoke(false);
        bool possible = false;
        for (int indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            OrderedIndexInspected?.Invoke(index);
            if (MatchOrderedIndex(table, index, original, facts, out _, out _, out _)) { possible = true; break; }
        }
        OrderedPrecheck?.Invoke(true);
        if (!possible) { return original; }
        OrderedCandidatesStarted?.Invoke();
        List<SqlIndexSeekPath>? candidates = null;
        for (int indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            if (!MatchOrderedIndex(table, index, original, facts, out var seek, out var proof, out bool reverse)) { continue; }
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
        SqlReadOrder facts, out SqlIndexSeekPath? seek, out string? proof, out bool reverse)
    {
        seek = null; proof = null; reverse = false;
        if (index.Posting is not null) { return false; }
        seek = SqlReadOrder.FindSeek(original, index);
        // If every sort key is constant, retain the selective path. Adding unrelated
        // full trees here would issue extra count probes even on an exact NULL range.
        if (seek is null && original is SqlIndexSeekPath &&
            facts.MatchesOrdering(table, 0, null, 0, null, out _)) { return false; }
        // Ordinary access has already performed the same strong implication proof,
        // including for an unbounded partial path. Reuse that membership proof.
        if (index.Predicate is not null)
        {
            if (seek is not SqlPartialIndexSeekPath partial) { return false; }
            proof = partial.Proof;
        }
        return facts.MatchesOrdering(table, 0, index, seek?.Keys.FixedCount ?? 0,
            index.Predicate is null ? null : SqlPartialIndexPredicate.Bind(table, index,
                _catalog.DefaultCollation, _functions, _cancellationToken), out reverse);
    }

    private static int OrderingOrdinal(SqlBoundOrdering order, SqlCatalogTable table, IReadOnlyList<SqlProjection> projections)
        => order.Key is SqlBoundColumn column ? column.Ordinal
            : projections[((SqlBoundSlot)order.Key).Ordinal - table.Columns.Count].ColumnOrdinal!.Value;
}
