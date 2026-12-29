using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Binding has already proved partial-index membership and any removable ordering.
    // Resolve the winning tree in this statement, before EXPLAIN can advertise it.
    private SqlCoveredIndexPath? FindCoveredAccess(SqlSelectPlan select, CancellationToken token)
    {
        var table = select.Table;
        var indexes = _catalog.GetPlanningIndexes(table.ObjectId);
        if (indexes.Count == 0 || !_catalog.TryGetTable(table.Schema, table.Name, out var current)
            || !ReferenceEquals(current, table)) { return null; }

        // A covering scan of another index would discard the selected bounds.
        if (select.Access is SqlIndexSeekPath chosen) { return TryCover(select, chosen.Index, chosen, token); }
        for (int i = 0; i < indexes.Count; i++)
        {
            var index = indexes[i];
            if (index.Posting is null && index.Predicate is null && TryCover(select, index, null, token) is { } full) { return full; }
        }
        return null;
    }

    private SqlCoveredIndexPath? TryCover(SqlSelectPlan select, SqlCatalogIndex index, SqlIndexSeekPath? seek, CancellationToken token)
    {
        var table = select.Table;
        for (int i = 0; i < select.Projections.Count; i++)
        {
            var projection = select.Projections[i];
            if (projection.ColumnOrdinal is int ordinal ? !Available(ordinal) : !Supplied(projection.Value)) { return null; }
        }
        if (!Supplied(select.Where)) { return null; }
        for (int i = 0; i < select.OrderBy.Count; i++)
        {
            var key = select.OrderBy[i].Key;
            if (key is SqlBoundSlot slot && (uint)(slot.Ordinal - table.Columns.Count) < (uint)select.Projections.Count) { continue; }
            if (!Supplied(key)) { return null; }
        }
        // ADD COLUMN missing tails are interpreted with the current type modifiers. A
        // metadata-only widening can change a historical value after it was indexed.
        if (HasMissingValue(index.ColumnNames) || HasMissingValue(index.IncludedColumns)
            || HasMissingValue(index.PredicateColumns)) { return null; }
        if (!TryResolveSeekTree(table, index, out var tree)) { return null; }
        var definition = _definitions.Get(table, token);
        return new SqlCoveredIndexPath(seek ?? new SqlIndexSeekPath(index, SqlKeySet.All), tree,
            definition.GetKey(index.ColumnNames).Ordinals,
            index.IncludedColumns.Count == 0 ? [] : definition.GetKey(index.IncludedColumns).Ordinals);

        bool HasMissingValue(IReadOnlyList<string> names)
        {
            for (int i = 0; i < names.Count; i++)
            { if (table.Columns[FindColumnOrdinal(table, names[i])].MissingValueLiteral is not null) { return true; } }
            return false;
        }

        bool Available(int ordinal)
        {
            if ((uint)ordinal >= (uint)table.Columns.Count) { return false; }
            var column = table.Columns[ordinal];
            for (int i = 0; i < index.IncludedColumns.Count; i++)
            { if (string.Equals(column.Name, index.IncludedColumns[i], StringComparison.OrdinalIgnoreCase)) { return true; } }
            for (int i = 0; i < index.ColumnNames.Count; i++)
            {
                if (string.Equals(column.Name, index.ColumnNames[i], StringComparison.OrdinalIgnoreCase))
                { return SqlIndexKeyEncoding.CanReconstruct(column.Type, column.Collation ?? _catalog.DefaultCollation); }
            }
            return false;
        }

        // Closed admission: a new expression must declare all its source dependencies here.
        bool Supplied(SqlBoundExpression? value)
        {
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) { return false; }
            return value switch
            {
                null or SqlBoundConstant or SqlBoundParameter => true,
                SqlBoundColumn column => Available(column.Ordinal),
                SqlBoundBinary binary => Supplied(binary.Left) && Supplied(binary.Right),
                SqlBoundUnary unary => Supplied(unary.Operand),
                SqlBoundIsNull test => Supplied(test.Operand),
                SqlBoundBooleanTest test => Supplied(test.Operand),
                SqlBoundDistinct distinct => Supplied(distinct.Left) && Supplied(distinct.Right),
                SqlBoundBetween range => Supplied(range.LowOperand) && Supplied(range.HighOperand) && Supplied(range.Low) && Supplied(range.High),
                SqlBoundLike like => Supplied(like.Operand) && Supplied(like.Pattern) && Supplied(like.Escape),
                SqlBoundLogical logical => AllSupplied(logical.Operands),
                SqlBoundIn member => Supplied(member.Operand) && AllSupplied(member.Candidates),
                _ => false
            };
        }

        bool AllSupplied(SqlBoundExpression[] terms)
        {
            foreach (var term in terms) { if (!Supplied(term)) { return false; } }
            return true;
        }
    }

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> ReadCoveredAccess(
        SqlCatalogTable table, SqlCoveredIndexPath path, SqlStatementContext statement, CancellationToken token)
        => path.FetchHeap ? SeekRows(table, path.Seek, path.Tree, statement, token, indexOrdinals: path.KeyOrdinals)
            : CoveredRows(table, path, statement, token);

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> CoveredRows(
        SqlCatalogTable table, SqlCoveredIndexPath path, SqlStatementContext statement, CancellationToken token)
    {
        var snapshot = statement.Snapshot;
        for (int i = 0; i < path.Seek.Keys.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            bool reverse = path.Seek is SqlOrderedIndexPath { Reverse: true };
            int position = reverse ? path.Seek.Keys.Count - i - 1 : i;
            // A key-only unique lookup already has all the bytes it needs. An INCLUDE
            // payload belongs to a particular version and is read through its cursor.
            if (path.IncludedOrdinals.Length == 0 && path.Seek.Keys.UniquePoint(path.Seek.Index, position))
            {
                var key = path.Seek.Keys.Ranges is { } points ? points[position].Start.Bytes! :
                    EncodeUniqueKey(table, path.Seek, path.KeyOrdinals);
                if (!path.Tree.TryFindVisible(snapshot, key, out ulong entry, out bool others)) { continue; }
                if (!others)
                {
                    statement.Metrics.RecordsExamined++;
                    statement.Metrics.RecordIndexEntry();
                    var location = SqlRecordLocation.Unpack(entry);
                    yield return (location, DecodeCoveredRow(table, path, key, default, location));
                    continue;
                }
            }
            var range = BuildSeekRange(table, path.Seek, path.KeyOrdinals, position);
            var cursor = path.Tree.OpenCursor(snapshot, range, reverse, cancellationToken: token);
            try
            {
                while (cursor.MoveNextAsync(token).GetAwaiter().GetResult())
                {
                    statement.Metrics.RecordsExamined++;
                    statement.Metrics.RecordIndexEntry();
                    var location = SqlRecordLocation.Unpack(cursor.CurrentEntryReference);
                    var values = DecodeCoveredRow(table, path, cursor.CurrentKey.Encoded.Span, cursor.CurrentPayload.Span, location);
                    yield return (location, values);
                }
            }
            finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
        }
    }

    private object?[] DecodeCoveredRow(SqlCatalogTable table, SqlCoveredIndexPath path, ReadOnlySpan<byte> key, ReadOnlySpan<byte> payload,
        (PageId PageId, int SlotIndex) location)
    {
        var values = new object?[table.Columns.Count];
        try
        {
            SqlIndexKeyEncoding.DecodeCoveredKey(key, table, path.KeyOrdinals,
                path.Seek.Index.KeyOrders, _catalog.DefaultCollation, values);
            var reader = new DatabaseKeyReader(payload);
            foreach (int ordinal in path.IncludedOrdinals)
            { values[ordinal] = SqlRowCodec.ReadColumn(ref reader, table.Columns[ordinal]); }
            if (!reader.IsAtEnd) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
            return values;
        }
        catch (Exception exception) when (exception is DatabaseTypeException or ArgumentException or OverflowException)
        { throw new StorageCorruptionException(location.PageId, location.SlotIndex, ErrorMessages.CoveredIndexTupleInvalid, exception); }
    }
}
