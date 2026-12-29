using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    internal bool ForceHeapForCoveredReads { get; set; }

    // A bounded path already carries the planner's proof of partial-index membership.
    // Only a complete index can replace an unrestricted scan.
    internal SqlCoveredIndexPath? FindCoveredAccess(SqlRelationSource source, SqlIndexSeekPath? seek, CancellationToken token)
    {
        if (source.Reads is not { } reads) { return null; }
        var table = reads.Table;
        if (seek is not null)
        {
            return Cover(source, seek.Index, token, out var tree) is { } columns
                ? new(seek, tree, columns) { FetchHeap = ForceHeapForCoveredReads } : null;
        }
        var indexes = _catalog.GetPlanningIndexes(table.ObjectId);
        SqlIndexColumns? best = null;
        BTreeIndex? chosen = null;
        int pages = int.MaxValue;
        for (int i = 0; i < indexes.Count; i++)
        {
            var index = indexes[i];
            if (index.Predicate is null && Cover(source, index, token, out var candidate) is { } layout &&
                layout.EntryBytes <= layout.RowBytes)
            {
                int size = _indexManager.PageCount(index, candidate);
                if (size > pages || size == pages && (best is null || layout.EntryBytes >= best.EntryBytes)) { continue; }
                pages = size;
                best = layout;
                chosen = candidate;
            }
        }
        return best is null ? null : new(new SqlIndexSeekPath(best.Index, SqlKeySet.All), chosen!, best)
            { FetchHeap = ForceHeapForCoveredReads };
    }

    private SqlCoveredIndexPath? FindCoveredAccess(SqlSelectPlan select, CancellationToken token)
        => select.Access is SqlIndexSeekPath || select.Access.GetType() == typeof(SqlScanPath)
            ? FindCoveredAccess(select.Source, select.Access as SqlIndexSeekPath, token) : null;

    private SqlIndexColumns? Cover(SqlRelationSource source, SqlCatalogIndex index, CancellationToken token, out BTreeIndex tree)
    {
        tree = null!;
        if (source.Reads is not { } reads || index.Posting is not null) { return null; }
        var table = reads.Table;
        if (!_catalog.IsCurrent(table, index)) { return null; }
        var layout = _definitions.Get(table, token).GetIndex(index);
        return layout.Supplies(reads) && TryResolveSeekTree(table, index, out tree) ? layout : null;
    }

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> ReadCoveredAccess(
        SqlRelationSource source, SqlCoveredIndexPath path, SqlStatementContext statement, CancellationToken token)
        => path.FetchHeap || ForceHeapForCoveredReads
            ? SeekRowsCore<DataRow>(source, path.Seek, path.Tree, statement, token, null, path.Columns.Keys)
            : CoveredRows(source, path.Seek, path.Tree, path.Columns, statement, token);

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> CoveredRows(
        SqlRelationSource source, SqlIndexSeekPath seek, BTreeIndex tree, SqlIndexColumns layout,
        SqlStatementContext statement, CancellationToken token)
    {
        var reads = source.Reads!;
        reads.Close();
        var table = reads.Table;
        var snapshot = statement.Snapshot;
        for (int i = 0; i < seek.Keys.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            bool reverse = seek is SqlOrderedIndexPath { Reverse: true };
            int position = reverse ? seek.Keys.Count - i - 1 : i;
            if (seek.Keys.UniquePoint(seek.Index, position))
            {
                var key = seek.Keys.Ranges is { } points ? points[position].Start.Bytes! :
                    EncodeUniqueKey(table, seek, layout.Keys);
                BTreeEntry found = default;
                bool others;
                ulong entry;
                if (layout.Included.Length == 0 || reads.Count == 0)
                {
                    if (!tree.TryFindVisible(snapshot, key, out entry, out others)) { continue; }
                }
                else
                {
                    if (!tree.TryReadVisible(snapshot, key, out found, out others)) { continue; }
                    entry = found.EntryReference;
                }
                // Several versions can be visible under an old snapshot. In that case
                // only the cursor can deliver them all in the required order.
                if (!others)
                {
                    yield return ReadLeaf(reads, layout, statement, entry, key, found.Payload.Span, token);
                    continue;
                }
            }
            var range = BuildSeekRange(table, seek, layout.Keys, position);
            var cursor = tree.OpenCursor(snapshot, range, reverse, cancellationToken: token);
            try
            {
                while (cursor.MoveNextAsync(token).GetAwaiter().GetResult())
                {
                    yield return ReadLeaf(reads, layout, statement, cursor.CurrentEntryReference,
                        cursor.CurrentKey.Encoded.Span, cursor.CurrentPayload.Span, token);
                }
            }
            finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
        }
    }

    private ((PageId PageId, int SlotIndex) Location, object?[] Values) ReadLeaf(
        SqlReadColumns reads, SqlIndexColumns layout, SqlStatementContext statement, ulong entry,
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> payload, CancellationToken token)
    {
        var location = SqlRecordLocation.Unpack(entry);
        var table = reads.Table;
        var values = new object?[table.Columns.Count];
        try
        {
            if (reads.Count != 0)
            {
                SqlIndexKeyEncoding.DecodeCoveredKey(key, table, layout.Keys,
                    layout.Index.KeyOrders, _catalog.DefaultCollation, values, reads, layout.Originals.Length != 0);
                var reader = new DatabaseKeyReader(payload);
                ReadPayload(ref reader, layout.Included, reads, values);
                if (layout.Originals.Length != 0 && (byte)reader.PeekType() == byte.MaxValue)
                {
                    reader = new DatabaseKeyReader(default);
                    foreach (int ordinal in layout.Originals)
                    {
                        if (!reads.Contains(ordinal)) { continue; }
                        if (TryReadSeekRow(table, reads, entry, statement.Snapshot, statement,
                            _definitions.Get(table, token).MissingValues, false, out var row)) { return row; }
                        throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid);
                    }
                }
                else { ReadPayload(ref reader, layout.Originals, reads, values); }
                if (!reader.IsAtEnd) { throw new DatabaseTypeException(ErrorMessages.CoveredIndexTupleInvalid); }
                if (table.HasVirtualColumns)
                {
                    for (int i = 0; i < reads.End; i++)
                    { if (table.Columns[i].IsVirtual && reads.Contains(i)) { values[i] = _virtualRowPresent; } }
                }
            }
        }
        catch (Exception exception) when (exception is DatabaseTypeException or ArgumentException or OverflowException)
        { throw new StorageCorruptionException(location.PageId, location.SlotIndex, ErrorMessages.CoveredIndexTupleInvalid, exception); }
        statement.Metrics.RecordsExamined++;
        statement.Metrics.RecordIndexEntry(reads);
        statement.Metrics.RecordRowRead();
        return (location, values);
    }

    private static void ReadPayload(ref DatabaseKeyReader reader, int[] ordinals, SqlReadColumns reads, object?[] values)
    {
        foreach (int ordinal in ordinals)
        {
            if (reads.Contains(ordinal)) { values[ordinal] = SqlRowCodec.ReadColumn(ref reader, reads.Table.Columns[ordinal]); }
            else { reader.Skip(); }
        }
    }
}
