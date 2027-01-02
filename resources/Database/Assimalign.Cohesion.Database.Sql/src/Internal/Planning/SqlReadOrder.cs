using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Proves order and adjacency in the original column numbering, before a join moves
/// predicates to individual steps. No statement values or tree handles survive planning.
/// </summary>
[DebuggerDisplay("Read order")]
[DebuggerTypeProxy(typeof(SqlReadOrder.DebugView))]
internal sealed class SqlReadOrder
{
    private readonly IReadOnlyList<SqlCatalogColumn> _columns;
    private readonly Collation _default;
    private readonly int[] _class;
    private readonly bool[] _constant;
    private readonly bool[] _required;
    private readonly bool[] _fixed;
    private readonly List<(int Table, int[] Key, int[] Determines, int[] Ordinals)> _dependencies = [];
    private readonly IReadOnlyList<SqlBoundOrdering> _order;
    private readonly int[] _requested;
    private readonly int[]? _keys;
    private readonly SqlGroupPlan? _group;

    internal SqlReadOrder(SqlCatalog catalog, SqlCatalogTable? table, SqlJoinPlan? join,
        SqlBoundExpression? where, IReadOnlyList<SqlProjection> projections,
        IReadOnlyList<SqlBoundOrdering> order, bool distinct = false, SqlGroupPlan? group = null,
        SqlAccessPath? access = null)
    {
        _group = group;
        _columns = join?.Columns ?? table!.Columns;
        _default = catalog.DefaultCollation;
        _order = order;
        _class = new int[_columns.Count];
        _constant = new bool[_columns.Count];
        _required = new bool[_columns.Count];
        _fixed = new bool[_columns.Count];
        for (int i = 0; i < _class.Length; i++)
        {
            _class[i] = i;
            _required[i] = !_columns[i].IsNullable;
        }
        Restrictions(where);
        if (join is not null)
        {
            foreach (var step in join.Steps)
            {
                if (step.Kind == SqlJoinType.Inner) { Restrictions(step.Condition); }
            }
        }
        for (int i = 0; i < _class.Length; i++)
        {
            _constant[_class[i]] |= _constant[i];
            _required[_class[i]] |= _required[i];
        }
        for (int input = 0; input < (join?.Bindings.Count ?? 1); input++)
        {
            int offset = join?.Bindings[input].Offset ?? 0;
            var source = join?.Bindings[input].Source.Table ?? table!;
            var added = input == 0 ? null : join!.Steps[input - 1];
            // A key of one member cannot determine whether the whole block
            // matched. Its null extension is shared with all other members.
            if (added is SqlBlockStep) { continue; }
            foreach (var index in catalog.GetPlanningIndexes(source.ObjectId))
            {
                if (!index.IsUnique || index.Posting is not null) { continue; }
                if (index.Predicate is not null && FindSeek(join?.Inputs[input].Access ?? access, index) is not
                    (SqlPartialIndexSeekPath or SqlOrderedIndexPath { Proof: not null })) { continue; }
                var key = new int[index.ColumnNames.Count];
                var ordinals = new int[key.Length];
                bool required = true;
                for (int i = 0; i < key.Length; i++)
                {
                    int column = Column(source, offset, index.ColumnNames[i]);
                    ordinals[i] = column;
                    key[i] = _class[column];
                    required &= _required[key[i]];
                }
                if (added is { Kind: SqlJoinType.LeftOuter })
                {
                    // The null extension can repeat a missing key. Only the other
                    // side of a complete lookup, including every extra ON input,
                    // determines whether the row or the null extension is present.
                    if (LeftDeterminant(added, offset, source.Columns.Count, key) is not { } left)
                    { continue; }
                    key = left;
                }
                else if (!required) { continue; }
                int identity = added is { Kind: SqlJoinType.LeftOuter } ? -1 : input;
                _dependencies.Add((identity, key, _class[offset..(offset + source.Columns.Count)], ordinals));
            }
        }
        if (group is not null || distinct)
        {
            _keys = new int[group?.Keys.Count ?? projections.Count];
            for (int i = 0; i < _keys.Length; i++)
            {
                int ordinal = group is null ? Projection(projections[i])
                    : group.Keys[i].Value is SqlBoundColumn column ? column.Ordinal : -1;
                _keys[i] = Matches(ordinal, group?.Keys[i].Collation ?? projections[i].Collation)
                    ? _class[ordinal] : -1;
            }
        }
        _requested = new int[order.Count];
        for (int i = 0; i < order.Count; i++)
        {
            var expression = order[i].Key;
            int ordinal = -1;
            if (group is not null)
            {
                if (expression is SqlBoundSlot output && output.Ordinal >= group.Keys.Count + group.Aggregates.Count)
                {
                    int position = output.Ordinal - group.Keys.Count - group.Aggregates.Count;
                    expression = projections[position].Value!;
                }
                if (expression is SqlBoundSlot slot && slot.Ordinal < group.Keys.Count &&
                    group.Keys[slot.Ordinal].Value is SqlBoundColumn key) { ordinal = key.Ordinal; }
            }
            else if (expression is SqlBoundColumn column) { ordinal = column.Ordinal; }
            else if (expression is SqlBoundSlot slot && (uint)(slot.Ordinal - _columns.Count) < (uint)projections.Count)
            { ordinal = Projection(projections[slot.Ordinal - _columns.Count]); }
            _requested[i] = Matches(ordinal, order[i].Collation) ? _class[ordinal] : -1;
        }
    }

    // Range construction owns the partial-index proof. Reuse it even when
    // ordinary costing chose a different index or a scan.
    internal static SqlIndexSeekPath? FindSeek(SqlAccessPath? access, SqlCatalogIndex index)
    {
        if (access is not SqlIndexSeekPath seek) { return null; }
        if (ReferenceEquals(seek.Index, index)) { return seek; }
        if (seek.Cost is { } cost)
        {
            for (int i = 0; i < cost.Alternatives.Count; i++)
            { if (ReferenceEquals(cost.Alternatives[i].Index, index)) { return cost.Alternatives[i]; } }
        }
        return null;
    }

    private static int Projection(SqlProjection projection) => projection.ColumnOrdinal ??
        (projection.Value is SqlBoundColumn column ? column.Ordinal : -1);

    private bool Matches(int ordinal, SqlBoundCollation collation)
        => ordinal >= 0 && _columns[ordinal].Type.Type != DatabaseType.Json && collation.IsFixed &&
            (!SqlPlanner.IsText(_columns[ordinal].Type) ||
            collation.Resolve(null) == (_columns[ordinal].Collation ?? _default));

    // Zero denotes an unordered read. The sign distinguishes opposite walks.
    internal int Leading(SqlCatalogTable table, int offset, SqlCatalogIndex index)
    {
        int column = _class[Column(table, offset, index.ColumnNames[0])];
        return ((int)index.KeyOrders[0] & 2) == 0 ? column + 1 : -column - 1;
    }

    private bool Same(int a, int b, SqlBoundCollation collation)
        => _columns[a].Type.Type == _columns[b].Type.Type &&
            _columns[a].Type.ElementType?.Type == _columns[b].Type.ElementType?.Type &&
            _columns[a].Enum == _columns[b].Enum && Matches(a, collation) && Matches(b, collation);

    private void Restrictions(SqlBoundExpression? condition)
    {
        if (condition is null) { return; }
        foreach (var term in SqlPredicateImplication.Conjuncts(condition))
        {
            if (term is SqlBoundIsNull { IsNegated: false, Operand: SqlBoundColumn key })
            { _constant[key.Ordinal] = true; }
            if (term is SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equal &&
                (equal.Left as SqlBoundColumn ?? equal.Right as SqlBoundColumn) is { } column)
            {
                int a = column.Ordinal;
                var value = equal.Left == column ? equal.Right : equal.Left;
                if (value is SqlBoundColumn other && Same(a, other.Ordinal, equal.Collation))
                {
                    int from = _class[other.Ordinal], to = _class[a];
                    for (int i = 0; i < _class.Length; i++) { if (_class[i] == from) { _class[i] = to; } }
                }
                else if (value is SqlBoundConstant or SqlBoundParameter or SqlBoundSubquery { Independent: true } &&
                    Matches(a, equal.Collation)) { _constant[a] = true; }
            }
        }
        for (int i = 0; i < _required.Length; i++)
        { if (!_required[i]) { _required[i] = SqlPredicateImplication.RejectsNull(condition, i); } }
    }

    private int[]? LeftDeterminant(SqlJoinStep step, int offset, int count, int[] key)
    {
        var read = new HashSet<int>();
        var given = new HashSet<int>();
        foreach (var term in SqlPredicateImplication.Conjuncts(step.Condition))
        {
            if (!SqlPlanner.JoinRestrictionColumns(term, read, _columns)) { return null; }
            if (term is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal,
                Left: SqlBoundColumn a, Right: SqlBoundColumn b } eq || !Same(a.Ordinal, b.Ordinal, eq.Collation))
            { continue; }
            bool localA = a.Ordinal >= offset && a.Ordinal < offset + count;
            bool localB = b.Ordinal >= offset && b.Ordinal < offset + count;
            if (localA != localB) { given.Add(_class[localA ? a.Ordinal : b.Ordinal]); }
        }
        foreach (int column in key) { if (!given.Contains(column)) { return null; } }
        read.RemoveWhere(i => i >= offset && i < offset + count);
        var result = new int[read.Count];
        int next = 0;
        foreach (int i in read) { result[next++] = _class[i]; }
        return result;
    }

    private static int Column(SqlCatalogTable table, int offset, string name)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        { if (string.Equals(table.Columns[i].Name, name, StringComparison.OrdinalIgnoreCase)) { return offset + i; } }
        throw new UnreachableException();
    }

    private bool All(int[] columns)
    {
        foreach (int column in columns) { if (column < 0 || !_fixed[column]) { return false; } }
        return true;
    }

    // A newly determined row can supply the unique key of another table.
    private void Close()
    {
        bool changed;
        do
        {
            changed = false;
            foreach (var (_, key, determined, _) in _dependencies)
            {
                if (!All(key)) { continue; }
                foreach (int column in determined)
                {
                    changed |= !_fixed[column];
                    _fixed[column] = true;
                }
            }
        } while (changed);
    }

    private void Begin(SqlCatalogTable table, int offset, SqlCatalogIndex? index, int fixedPrefix)
    {
        _constant.CopyTo(_fixed, 0);
        for (int i = 0; i < fixedPrefix; i++)
        { _fixed[_class[Column(table, offset, index!.ColumnNames[i])]] = true; }
        Close();
    }

    internal bool MatchesOrdering(SqlCatalogTable table, int offset, SqlCatalogIndex? index,
        int fixedPrefix, SqlBoundExpression? predicate, out bool reverse)
    {
        reverse = false;
        if (_order.Count == 0) { return false; }
        Begin(table, offset, index, fixedPrefix);
        int position = 0;
        bool forward = true, backward = true;
        for (int i = 0; i < _order.Count; i++)
        {
            int desired = _requested[i];
            if (desired < 0) { return false; }
            if (_fixed[desired]) { continue; }
            if (index is null) { return false; }
            int ordinal;
            do
            {
                if (position == index.ColumnNames.Count) { return false; }
                ordinal = Column(table, offset, index.ColumnNames[position++]);
            } while (_fixed[_class[ordinal]]);
            if (_class[ordinal] != desired) { return false; }
            int direction = (int)index.KeyOrders[position - 1];
            bool descending = (direction & 2) != 0, first = (direction & 1) == 0;
            bool required = _required[desired] || SqlPredicateImplication.RejectsNull(predicate, ordinal - offset);
            forward &= _order[i].IsDescending == descending && (required || _order[i].NullsFirst == first);
            backward &= _order[i].IsDescending != descending && (required || _order[i].NullsFirst != first);
            _fixed[desired] = true;
            Close();
        }
        reverse = !forward && backward;
        return forward || backward;
    }

    internal SqlReadStrategy? Match(int driver, SqlCatalogTable table, int offset,
        SqlCatalogIndex? index, int fixedPrefix, SqlBoundExpression? predicate)
    {
        bool sorted = MatchesOrdering(table, offset, index, fixedPrefix, predicate, out bool reverse);
        if (_keys is null) { return sorted ? new(null, null, true, reverse, 0) : null; }
        Begin(table, offset, index, fixedPrefix);
        var slots = new List<int>();
        var read = new List<int>();
        int prefix = 0;
        // The two inclusions: take only group keys, then check that they
        // determine the entire group. Compare just the slots taken here.
        while (!All(_keys) && index is not null && prefix < index.ColumnNames.Count)
        {
            int raw = Column(table, offset, index.ColumnNames[prefix]);
            int column = _class[raw];
            if (!_fixed[column])
            {
                int slot = Array.IndexOf(_keys, column);
                if (slot < 0) { break; }
                slots.Add(slot);
                read.Add(raw);
                _fixed[column] = true;
                Close();
            }
            prefix++;
        }
        if (!All(_keys))
        {
            // Even a heap delivers the entire expansion of one driver row
            // before the next. A nonnullable unique key names that row.
            bool identified = false;
            foreach (var dependency in _dependencies)
            {
                if (dependency.Table != driver) { continue; }
                Begin(table, offset, index, fixedPrefix);
                slots.Clear();
                read.Clear();
                for (int i = 0; i < dependency.Key.Length; i++)
                {
                    int column = dependency.Key[i];
                    if (_fixed[column]) { continue; }
                    int slot = Array.IndexOf(_keys, column);
                    if (slot < 0) { break; }
                    slots.Add(slot);
                    read.Add(dependency.Ordinals[i]);
                    _fixed[column] = true;
                }
                if (!All(dependency.Key)) { continue; }
                Close();
                if (All(_keys)) { identified = true; prefix = 0; break; }
            }
            if (!identified) { return _group is null && sorted ? new(null, null, true, reverse, 0) : null; }
        }

        // A sort on an unprojected, varying column can change which duplicate
        // is first. Leave that choice to the ordinary sorted DISTINCT.
        if (_group is null && !sorted && !All(_requested)) { return null; }
        bool[]? adjacent = null;
        if (_group is not null)
        {
            for (int i = 0; i < _group.Aggregates.Count; i++)
            {
                var call = _group.Aggregates[i];
                if (call.Call.Quantifier != SqlSetQuantifier.Distinct ||
                    call.Arguments is not [SqlBoundColumn argument] || !Matches(argument.Ordinal, call.ArgumentCollations[0]))
                { continue; }
                int column = _class[argument.Ordinal];
                if (!_fixed[column])
                {
                    if (index is null) { continue; }
                    int next = prefix;
                    while (next < index.ColumnNames.Count && _fixed[_class[Column(table, offset, index.ColumnNames[next])]])
                    { next++; }
                    if (next == index.ColumnNames.Count || _class[Column(table, offset, index.ColumnNames[next])] != column)
                    { continue; }
                }
                (adjacent ??= new bool[_group.Aggregates.Count])[i] = true;
            }
            if (_keys.Length == 0 && adjacent is null) { return null; }
        }
        bool single = false;
        if (_group?.Input is SqlSelectPlan)
        {
            foreach (var dependency in _dependencies)
            { if (All(dependency.Key)) { single = true; break; } }
        }
        return new([.. slots], adjacent, sorted, reverse, prefix, single, [.. read]);
    }

    private sealed class DebugView
    {
        public DebugView(SqlReadOrder value) { _ = value; }
    }
}

internal record SqlReadStrategy(int[]? Slots, bool[]? Adjacent, bool SortRemoved,
    bool Reverse, int Prefix, bool SingleRow = false, int[]? ReadColumns = null);
