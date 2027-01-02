using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The numbers of rows and of different values that the search of a join works with. An index is asked for a few places,
// everything else is assumed. Nothing here runs a part of the statement, and no failure of the statement shows here.
internal sealed partial class SqlPlanExecutor
{
    // Nothing counts the values of a column without an index. A name has one for each row and a status has three, so the
    // square root of the rows lies between. This is the least number: the rows of a small table mostly have a name each.
    private const double assumedValues = 32;

    // The rows of a table without an index, and of a query that says nothing about its result.
    private const long assumedRows = 4096;

    private const double systemRows = 100;
    private const double recursiveRounds = 10;

    // The keys that an index shows to tell how many of its entries belong together, and the searches that one look serves.
    private const int keySamples = 5;
    private const int sampleSearches = 64;

    private static readonly ConditionalWeakTable<BTreeIndex, KeySample> _samples = new();

    private static readonly Func<int, double> _unmeasured = static _ => assumedValues;

    private static double AssumedValues(double rows) => Math.Max(1, Math.Min(rows, Math.Max(assumedValues, Math.Sqrt(rows))));

    private static SqlCatalogIndex? LeadingIndex(SqlCatalogIndex[] indexes, string column, bool isKey)
        => Array.Find(indexes, index => index is { Predicate: null, Posting: null } &&
            (!isKey || index is { IsUnique: true, ColumnNames.Count: 1 }) &&
            string.Equals(index.ColumnNames[0], column, StringComparison.OrdinalIgnoreCase));

    // Domain is the size of the key that the values of the column come from, or infinity. It is the most that the column can have,
    // so it counts only where no index shows how many there are. A small table is not worth that look.
    private double ColumnValues(SqlCatalogTable table, SqlCatalogIndex[] indexes, SqlCatalogColumn column, double rows, double domain,
        Cardinalities known, CancellationToken cancellationToken)
    {
        rows = Math.Max(1, rows);
        if (LeadingIndex(indexes, column.Name, isKey: true) is not null) { return rows; }
        if (column.Type.Type == DatabaseType.Boolean) { return Math.Min(rows, 2); }
        if (rows > assumedValues && LeadingIndex(indexes, column.Name, isKey: false) is { } index &&
            SampleKeys(table, index, rows, known, cancellationToken) is { } sample && GroupRows(index, sample, 1) is > 0 and var matching)
        { return Math.Clamp(sample.Entries / matching, 1, rows); }
        return double.IsPositiveInfinity(domain) ? AssumedValues(rows) : Math.Clamp(domain, 1, rows);
    }

    // A join that is computed once can repeat the rows of a table. It has no values that the table does not have.
    private double GroupValues(SqlJoinPlan group, int ordinal, double domain, Cardinalities known, CancellationToken cancellationToken)
    {
        while (true)
        {
            var binding = group.Bindings[SqlPlanner.InputOf(group.Bindings, ordinal)];
            if (binding.Source.Derived is SqlJoinOperand { Query: SqlJoinPlan inner }) { group = inner; continue; }
            if (binding.Source.Table is not { } table) { return AssumedValues(DerivedRows(binding.Source, known, cancellationToken).Rows); }
            return ColumnValues(table, IndexesByName(binding), binding.Source.Columns[ordinal - binding.Offset], TableSize(table, null), domain,
                known, cancellationToken);
        }
    }

    // The columns of one table by their place in the rows of a plan. Each one is measured when it is asked for the first time.
    private Func<int, double> ColumnValues(SqlCatalogTable table, int offset, Cardinalities known, CancellationToken cancellationToken)
    {
        double rows = 0;
        double[]? values = null;
        SqlCatalogIndex[] indexes = [];
        return ordinal =>
        {
            if (values is null)
            {
                values = new double[table.Columns.Count];
                rows = TableSize(table, null);
                indexes = [.. _catalog.GetPlanningIndexes(table.ObjectId)];
            }
            ref double count = ref values[ordinal - offset];
            if (count == 0)
            { count = ColumnValues(table, indexes, table.Columns[ordinal - offset], rows, double.PositiveInfinity, known, cancellationToken); }
            return count;
        };
    }

    /// <summary>
    /// Reads a few keys of an index at places that lie evenly in its entries. One look serves the next searches as well.
    /// </summary>
    /// <param name="table">The table of the index.</param>
    /// <param name="index">A B-tree index.</param>
    /// <param name="rows">The rows of the table.</param>
    /// <param name="known">What the search has learned so far.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <returns>The keys, or <see langword="null"/> when the index is gone.</returns>
    private KeySample? SampleKeys(SqlCatalogTable table, SqlCatalogIndex index, double rows, Cardinalities known,
        CancellationToken cancellationToken)
    {
        if (known.Samples?.TryGetValue(index, out var sample) == true) { return sample; }
        if (!TryResolveSeekTree(table, index, out var tree)) { return null; }
        // A table can keep its size while its keys change, so no look serves for ever.
        if (!_samples.TryGetValue(tree, out sample) || Math.Abs(rows - sample.TableRows) * 8 > sample.TableRows ||
            ++sample.Searches >= sampleSearches)
        {
            double total = index.Predicate is null ? rows : tree.EstimateRange(IndexKeyRange.All);
            double entries = SeekableEntries(table, index, total, cancellationToken);
            bool nullsFirst = ((int)index.KeyOrders[0] & 1) == 0;
            var keys = new List<IndexKey>(keySamples);
            for (int i = 0; i < keySamples && entries > 0; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double place = ((nullsFirst ? total - entries : 0) + (i + 0.5) / keySamples * entries) / total;
                if (tree.TrySampleKey(place, out var key) && key.Encoded.Span[0] != (nullsFirst ? (byte)0 : (byte)255)) { keys.Add(key); }
            }
            sample = new(tree, rows, entries, keys, new double[index.ColumnNames.Count]);
            _samples.AddOrUpdate(tree, sample);
        }
        (known.Samples ??= new(ReferenceEqualityComparer.Instance)).Add(index, sample);
        return sample;
    }

    /// <summary>
    /// Asks an index how many entries have the same first columns as one of its keys.
    /// </summary>
    /// <remarks>
    /// Each key was picked by the number of its entries. The arithmetic mean of such samples is the group of an average
    /// entry and the harmonic mean the group of an average key. The two differ where a few keys have most of the entries. The
    /// geometric mean lies between them, so neither a rare key nor a frequent one decides alone.
    /// </remarks>
    /// <param name="index">The index.</param>
    /// <param name="sample">The keys that it showed.</param>
    /// <param name="columns">The number of first columns.</param>
    /// <returns>The rows of one group, or zero when the index showed no key.</returns>
    private static double GroupRows(SqlCatalogIndex index, KeySample sample, int columns)
    {
        if (sample.Keys.Count == 0) { return 0; }
        ref double group = ref sample.Groups[columns - 1];
        double rows = Volatile.Read(ref group);
        if (rows == 0)
        {
            foreach (var key in sample.Keys)
            {
                var bytes = key.Encoded.Span;
                var prefix = new SqlKeyBound(bytes[..SqlIndexKeyEncoding.PrefixLength(bytes, index.KeyOrders, columns)].ToArray(), [], false);
                rows += Math.Log(Math.Max(1, sample.Tree.EstimateRange(SqlKeyRange.Point(prefix).Physical())));
            }
            rows = Math.Exp(rows / sample.Keys.Count);
            Volatile.Write(ref group, rows);
        }
        return rows;
    }

    // An equality never finds the entries whose first column is NULL.
    private double SeekableEntries(SqlCatalogTable table, SqlCatalogIndex index, double entries, CancellationToken cancellationToken)
    {
        var leading = table.Columns[_definitions.Get(table, cancellationToken).GetKey(index.ColumnNames).Ordinals[0]];
        if (!leading.IsNullable || !TryResolveSeekTree(table, index, out var tree)) { return entries; }
        var order = index.KeyOrders[0];
        var bytes = SqlIndexKeyEncoding.Component(new DatabaseKeyWriter(), leading, null, leading.Collation ?? _catalog.DefaultCollation, order, false);
        var marker = new SqlKeyBound(bytes, [null], false);
        var range = ((int)order & 1) == 0
            ? new SqlKeyRange(marker with { After = true }, SqlKeyBound.Last) : new SqlKeyRange(default, marker);
        return Math.Min(entries, tree.EstimateRange(range.Physical()));
    }

    // The rows that a condition keeps, as a part of all rows. A missing condition keeps all of them.
    private static double Share(SqlBoundExpression? term, Func<int, double> values)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (term)
        {
            case null: return 1;
            case SqlBoundConstant constant: return constant.Value is true ? 1 : 0;
            case SqlBoundColumn or SqlBoundBooleanTest: return 0.5;
            case SqlBoundUnary { Operator: SqlUnaryOperator.Not } not: return 1 - Share(not.Operand, values);
            case SqlBoundLogical logical:
                double kept = 1;
                foreach (var operand in logical.Operands)
                { kept *= logical.IsOr ? 1 - Share(operand, values) : Share(operand, values); }
                return logical.IsOr ? 1 - kept : kept;
            case SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equal: return EqualShare(equal.Left, equal.Right, values);
            case SqlBoundBinary { Operator: SqlBinaryOperator.NotEqual } different:
                return 1 - EqualShare(different.Left, different.Right, values);
            case SqlBoundDistinct distinct: return Negated(1 - EqualShare(distinct.Left, distinct.Right, values), distinct.IsNegated);
            case SqlBoundIn list:
                return Negated(Math.Min(1, list.Candidates.Length * EqualShare(list.Operand, list.Operand, values)), list.IsNegated);
            case SqlBoundBetween between: return Negated(1d / 9, between.IsNegated);
            case SqlBoundLike like: return Negated(0.05, like.IsNegated);
            case SqlBoundIsNull isNull: return Negated(EqualShare(isNull.Operand, isNull.Operand, values), isNull.IsNegated);
            default: return 1d / 3;
        }

        static double Negated(double share, bool isNegated) => isNegated ? 1 - share : share;
    }

    private static double EqualShare(SqlBoundExpression left, SqlBoundExpression right, Func<int, double> values)
    {
        double most = Math.Max(left is SqlBoundColumn a ? values(a.Ordinal) : 0, right is SqlBoundColumn b ? values(b.Ordinal) : 0);
        return 1 / (most == 0 ? assumedValues : most);
    }

    // The rows of an input that no table stores: the expected ones, and the most that it can give or infinity.
    private (double Rows, double Most) DerivedRows(SqlRelationSource source, Cardinalities known, CancellationToken cancellationToken)
    {
        if (source.Derived is not { } relation) { return (systemRows, double.PositiveInfinity); }
        if (relation.IsRecursiveReference) { return (assumedRows, double.PositiveInfinity); }
        if (!relation.IsCommonTable) { return RowsOf(relation.Query, known, cancellationToken); }
        // Queries of a WITH that name each other twice would double the work with every one of them.
        if (known.Relations?.TryGetValue(relation, out var rows) == true) { return rows; }
        rows = RowsOf(relation.Query, known, cancellationToken);
        (known.Relations ??= new(ReferenceEqualityComparer.Instance)).Add(relation, rows);
        return rows;
    }

    private (double Rows, double Most) RowsOf(SqlPlan plan, Cardinalities known, CancellationToken cancellationToken)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        cancellationToken.ThrowIfCancellationRequested();
        double rows, most;
        switch (plan)
        {
            case SqlRowScanPlan { Body.Query: { } body }:
                (rows, most) = RowsOf(body, known, cancellationToken);
                return (Math.Max(1, rows), Math.Max(1, most));
            case SqlRowScanPlan scan: return (scan.Estimate, scan.ExactRows ?? double.PositiveInfinity);
            case SqlSubqueryPlan nested: return RowsOf(nested.Input, known, cancellationToken);
            case SqlCorrelatedSubqueryPlan nested: return RowsOf(nested.Input, known, cancellationToken);
            case SqlWithPlan nested: return RowsOf(nested.Input, known, cancellationToken);
            case SqlSequenceScopePlan nested: return RowsOf(nested.Input, known, cancellationToken);
            case SqlLockRowsPlan nested: return RowsOf(nested.Input, known, cancellationToken);
            case SqlConstantPlan constant: return Limited(Share(constant.Where, _unmeasured), 1, constant.Offset, constant.Limit);
            case SqlSystemViewPlan view:
                return Limited(systemRows * Share(view.Where, _unmeasured), double.PositiveInfinity, view.Offset, view.Limit);
            case SqlSelectPlan select:
                var values = ColumnValues(select.Table, 0, known, cancellationToken);
                (rows, most) = StoredRows(select.Table, select.Access, select.Where, 0, values, cancellationToken);
                if (select.IsDistinct) { rows = DistinctRows(rows, select.Projections, values); }
                return Limited(rows, most, select.Offset, select.Limit);
            case SqlJoinPlan join:
                (rows, most) = JoinedRows(join, known, cancellationToken);
                if (join.IsDistinct) { rows = DistinctRows(rows, join.Projections, null); }
                return Limited(rows, most, join.Offset, join.Limit);
            case SqlGroupPlan group:
                if (group.Keys.Count == 0 && group is not SqlGroupingSetsPlan) { (rows, most) = (1, 1); }
                else
                {
                    (rows, most) = RowsOf(group.Input, known, cancellationToken);
                    var columns = group.Input is SqlSelectPlan { Table: { } table } ? ColumnValues(table, 0, known, cancellationToken) : null;
                    double different = 1;
                    foreach (var key in group.Keys)
                    { different *= columns is not null && key.Value is SqlBoundColumn column ? columns(column.Ordinal) : AssumedValues(rows); }
                    rows = Math.Min(rows, different);
                    if (group is SqlGroupingSetsPlan) { most = double.PositiveInfinity; }
                }
                return Limited(rows * Share(group.Having, _unmeasured), most, group.Offset, group.Limit);
            case SqlDistinctOnPlan distinct:
                (rows, most) = RowsOf(distinct.Input, known, cancellationToken);
                return Limited(Math.Min(rows, AssumedValues(rows)), most, distinct.Offset, distinct.Limit);
            case SqlWindowAggregatePlan window:
                (rows, most) = RowsOf(window.Input, known, cancellationToken);
                return Limited(rows, most, window.Offset, window.Limit);
            case SqlSetOperationPlan operation:
                (rows, most) = RowsOf(operation.Operands[0].Query, known, cancellationToken);
                for (int i = 1; i < operation.Operands.Count && operation.Operator != SqlSetOperator.Except; i++)
                {
                    var next = RowsOf(operation.Operands[i].Query, known, cancellationToken);
                    (rows, most) = operation.Operator == SqlSetOperator.Union ? (rows + next.Rows, most + next.Most)
                        : (Math.Min(rows, next.Rows), Math.Min(most, next.Most));
                }
                return Limited(rows, most, operation.Offset, operation.Limit);
            case SqlRecursiveUnionPlan recursive:
                return (recursiveRounds * RowsOf(recursive.Anchor.Query, known, cancellationToken).Rows, double.PositiveInfinity);
            default: return (assumedRows, double.PositiveInfinity);
        }
    }

    // Each column has its own number of values, and the result has no more rows than they can combine to.
    private static double DistinctRows(double rows, IReadOnlyList<SqlProjection> projections, Func<int, double>? values)
    {
        double different = 1;
        foreach (var projection in projections)
        { different *= values is not null && projection.ColumnOrdinal is int ordinal ? values(ordinal) : AssumedValues(rows); }
        return Math.Min(rows, different);
    }

    private static (double Rows, double Most) Limited(double rows, double most, SqlRowCount? offset, SqlRowCount? limit)
    {
        double skipped = CostCount(offset, 0), kept = CostCount(limit, double.PositiveInfinity);
        // The value of an expression is not known before the query runs.
        if (double.IsPositiveInfinity(skipped)) { skipped = 0; }
        return (Math.Min(Math.Max(0, rows - skipped), kept), Math.Min(Math.Max(0, most - skipped), kept));
    }

    // A join that was not searched runs in its written order. Its rows are known when every step finds them through an index.
    private (double Rows, double Most) JoinedRows(SqlJoinPlan plan, Cardinalities known, CancellationToken cancellationToken)
    {
        if (plan.IsEmpty) { return (0, 0); }
        if (plan is SqlSearchedJoinPlan searched) { return (searched.JoinedRows, double.PositiveInfinity); }
        if (plan.Tree is not null) { return (assumedRows, double.PositiveInfinity); }
        int first = plan.FirstBinding;
        var (source, _, offset) = plan.Bindings[first];
        var filter = plan.Steps.Count == 0 ? plan.Where : plan.Inputs[first].Filter;
        double rows, most;
        if (source.Table is { } stored)
        {
            (rows, most) = StoredRows(stored, plan.Inputs[first].Access, filter, offset,
                ColumnValues(stored, offset, known, cancellationToken), cancellationToken);
        }
        else
        {
            (rows, most) = DerivedRows(source, known, cancellationToken);
            rows *= Share(filter, _unmeasured);
        }
        for (int i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            if (step.Access is not { } path || plan.Bindings[path.InnerBinding].Source.Table is not { } table)
            { return (assumedRows, double.PositiveInfinity); }
            if (path.Index.IsUnique && path.OuterOrdinals.Count == path.Index.ColumnNames.Count) { continue; }
            most = double.PositiveInfinity;
            if (SampleKeys(table, path.Index, TableSize(table, null), known, cancellationToken) is not { } sample ||
                GroupRows(path.Index, sample, path.OuterOrdinals.Count) is not (> 0 and var matching)) { return (assumedRows, most); }
            rows *= matching;
        }
        return (rows, most);
    }

    private (double Rows, double Most) StoredRows(SqlCatalogTable table, SqlAccessPath access, SqlBoundExpression? filter, int offset,
        Func<int, double> values, CancellationToken cancellationToken)
    {
        if (access is SqlCoveredIndexPath covered) { access = covered.Seek; }
        if (access is SqlEmptyPath) { return (0, 0); }
        if (Unique(access) || access is SqlOuterSeekPath { IsUniqueKey: true }) { return (1, 1); }
        double rows, most = double.PositiveInfinity;
        // The path of an enclosing row serves conditions that the filter still names.
        if (IsOuterKey(access)) { return (Math.Min(TableSize(table, null), SqlOuterSeekPath.AssumedRows), most); }
        ReadOnlySpan<int> counted = [];
        if (access is SqlIndexSeekPath { Keys.IsAll: false } seek)
        {
            counted = _definitions.Get(table, cancellationToken).GetKey(seek.Index.ColumnNames).Ordinals.AsSpan(0, seek.Keys.Depth);
            if (seek.Cost?.Estimate is { } observed)
            {
                rows = observed.Count;
                if (observed.IsComplete) { most = rows; }
            }
            else { rows = EstimateEntries(table, seek, cancellationToken); }
        }
        else { rows = TableSize(table, null); }
        foreach (var term in SqlPredicateImplication.Conjuncts(filter))
        {
            int ordinal = ComparedColumn(term);
            if (ordinal < 0 || !counted.Contains(ordinal - offset)) { rows *= Share(term, values); }
        }
        return (rows, most);
    }

    // What a search has learned about its inputs. It asks for nothing twice.
    private sealed class Cardinalities
    {
        public Dictionary<SqlDerivedRelation, (double Rows, double Most)>? Relations { get; set; }

        public Dictionary<SqlCatalogIndex, KeySample>? Samples { get; set; }
    }

    // What an index has shown. Entries are the ones that an equality can find. Groups holds the rows of a group by the number of its
    // columns, zero while nobody asked. Statements share it: two that work out one group at a time write the same number.
    private sealed record KeySample(BTreeIndex Tree, double TableRows, double Entries, List<IndexKey> Keys, double[] Groups)
    {
        public int Searches { get; set; }

        // Whole-tree observations expire with the same keys. Never share
        // observations of a restricted range or values from its snapshot.
        internal double FirstRun { get; set; } = double.NaN;
        internal double PageChanges { get; set; } = double.NaN;
    }
}
