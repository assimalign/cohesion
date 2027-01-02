using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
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
                (index.IsClustered || layout.EntryBytes <= layout.RowBytes))
            {
                int size = _indexManager.PageCount(index, candidate);
                if (size > pages || size == pages && (best is null || layout.EntryBytes >= best.EntryBytes)) { continue; }
                pages = size;
                best = layout;
                chosen = candidate;
            }
        }
        // A retained owner is absent from the live planning directory. Its own
        // clustered index remains the only complete scan of its rows.
        if (table.ClusteredIndex is { } main)
        {
            var tree = MainTree(table, main);
            if (best is null)
            {
                best = _definitions.Get(table, token).GetIndex(main);
                chosen = tree;
            }
        }
        return best is null ? null : new(new SqlIndexSeekPath(best.Index, SqlKeySet.All), chosen!, best)
            { FetchHeap = ForceHeapForCoveredReads };
    }

    private SqlCoveredIndexPath? FindCoveredAccess(SqlSelectPlan select, CancellationToken token)
    {
        if (select.Access is not SqlIndexSeekPath && select.Access.GetType() != typeof(SqlScanPath)) { return null; }
        var leaf = FindCoveredAccess(select.Source, select.Access as SqlIndexSeekPath, token);
        return leaf is not null && select.Access is SqlScanPath { Cost: PageCost cost }
            ? leaf with { Seek = leaf.Seek with { Cost = cost } } : leaf;
    }

    private SqlIndexColumns? Cover(SqlRelationSource source, SqlCatalogIndex index, CancellationToken token, out BTreeIndex tree)
    {
        tree = null!;
        if (source.Reads is not { } reads || index.Posting is not null) { return null; }
        var table = reads.Table;
        if (index.IsClustered && ReferenceEquals(table.ClusteredIndex, index))
        {
            tree = MainTree(table, index);
            return _definitions.Get(table, token).GetIndex(index);
        }
        if (!_catalog.IsCurrent(table, index)) { return null; }
        if (table.ClusteredIndex is { } main) { _ = MainTree(table, main); }
        var layout = _definitions.Get(table, token).GetIndex(index);
        return layout.Supplies(reads) && TryResolveSeekTree(table, index, out tree) ? layout : null;
    }

    private IEnumerable<(SqlRowId Row, object?[] Values)> ReadCoveredAccess(
        SqlRelationSource source, SqlCoveredIndexPath path, SqlStatementContext statement, CancellationToken token)
        => !path.Seek.Index.IsClustered && (path.FetchHeap || ForceHeapForCoveredReads)
            ? SeekRowsCore<DataRow>(source, path.Seek, path.Tree, statement, token, null, path.Columns.Keys)
            : CoveredRows(source, path.Seek, path.Tree, path.Columns, statement, token);

    private IEnumerable<(SqlRowId Row, object?[] Values)> CoveredRows(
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
                if (table.ClusteredIndex is null && layout.Included.Length == 0 || reads.Count == 0)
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
                    yield return ReadLeaf(reads, layout, statement, new SqlRowId(entry), key, found.Payload.Span, token);
                    continue;
                }
            }
            var range = BuildSeekRange(table, seek, layout.Keys, position);
            var cursor = tree.OpenCursor(snapshot, range, reverse, cancellationToken: token);
            try
            {
                while (cursor.MoveNextAsync(token).GetAwaiter().GetResult())
                {
                    yield return ReadLeaf(reads, layout, statement, new SqlRowId(cursor.CurrentEntryReference),
                        cursor.CurrentKey.Encoded.Span, cursor.CurrentPayload.Span, token);
                }
            }
            finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
        }
    }

    private (SqlRowId Row, object?[] Values) ReadLeaf(
        SqlReadColumns reads, SqlIndexColumns layout, SqlStatementContext statement, SqlRowId rowId,
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> payload, CancellationToken token)
    {
        var table = reads.Table;
        if (layout.Index.IsClustered)
        {
            statement.Metrics.RecordsExamined++;
            return (rowId, DecodeClustered(table, layout, rowId, key, payload, reads, token));
        }
        var values = new object?[table.Columns.Count];
        try
        {
            if (reads.Count != 0)
            {
                SqlIndexKeyEncoding.DecodeCoveredKey(key, table, layout.Keys,
                    layout.Index.KeyOrders, _catalog.DefaultCollation, values, reads, layout.Originals.Length != 0);
                ReadOnlySpan<byte> clusteringKey = default;
                if (table.ClusteredIndex is { } main)
                {
                    clusteringKey = SqlRowVersions.ReadClusteringKey(payload);
                    payload = payload[(sizeof(ushort) + clusteringKey.Length)..];
                    var clustering = _definitions.Get(table, token).GetIndex(main);
                    SqlIndexKeyEncoding.DecodeCoveredKey(clusteringKey, table, clustering.Keys, main.KeyOrders,
                        _catalog.DefaultCollation, values, reads, originals: true);
                }
                var reader = new DatabaseKeyReader(payload);
                ReadPayload(ref reader, layout.Included, reads, values);
                if (layout.Originals.Length != 0 && (byte)reader.PeekType() == byte.MaxValue)
                {
                    reader = new DatabaseKeyReader(default);
                    foreach (int ordinal in layout.Originals)
                    {
                        if (!reads.Contains(ordinal)) { continue; }
                        if (table.ClusteredIndex is not null)
                        {
                            return FetchClustered(table, reads, rowId, clusteringKey, statement.Snapshot, statement,
                                pinned: true, token)!.Value;
                        }
                        if (TryReadSeekRow(table, reads, rowId, statement.Snapshot, statement,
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
        { throw SqlRowVersions.Corrupt(table, rowId, ErrorMessages.CoveredIndexTupleInvalid, exception); }
        statement.Metrics.RecordsExamined++;
        statement.Metrics.RecordIndexEntry(reads);
        statement.Metrics.RecordRowRead();
        return (rowId, values);
    }

    // A change of clustering always makes a new owner, so an owner keeps one main tree for its whole
    // life, whatever its descriptions say. The catalog lists the tree as retired before a drop or a
    // replacement takes it from the directory, so a running statement reads its table to the end.
    private BTreeIndex MainTree(SqlCatalogTable table, SqlCatalogIndex index)
    {
        if (_indexManager.TryGetIndex(table.ObjectId, index.Name, out var tree) ||
            _catalog.TryGetRetiredMainTree(table.ObjectId, out tree)) { return tree; }
        throw new StorageCorruptionException(default, string.Format(System.Globalization.CultureInfo.CurrentCulture,
            ErrorMessages.ClusteredTreeMissing, index.Name, table.Schema, table.Name));
    }

    private BTreeIndex RowNumberTree(SqlCatalogTable table)
    {
        if (table.RowNumberIndex is { } numbers &&
            (_indexManager.TryGetIndex(table.ObjectId, numbers.Name, out var tree, numbers.RowNumberOwner) ||
             _catalog.TryGetRetiredMainTree(numbers.RowNumberOwner, out tree))) { return tree; }
        throw new StorageCorruptionException(default, ErrorMessages.IndexShapeInvalid);
    }

    private BTreeIndex? LastPostingTree(SqlCatalogTable table, SqlCatalogIndex? removed)
    {
        if (table.RowNumberIndex is null || removed?.Posting is null) { return null; }
        foreach (var other in _catalog.GetIndexes(table.ObjectId))
        {
            if (other.Posting is not null && other != removed) { return null; }
        }
        return RowNumberTree(table);
    }

    private Dictionary<ulong, BTreeIndex>? FindMainTrees(IReadOnlyList<SqlCatalogTable> tables)
    {
        Dictionary<ulong, BTreeIndex>? trees = null;
        foreach (var table in tables)
        {
            if (table.ClusteredIndex is { } main && _indexManager.TryGetIndex(table.ObjectId, main.Name, out var tree))
            { (trees ??= []).Add(table.ObjectId, tree); }
            if (table.RowNumberIndex is { } numbers)
            { (trees ??= []).Add(numbers.RowNumberOwner, RowNumberTree(table)); }
        }
        return trees;
    }

    private object?[] DecodeClustered(SqlCatalogTable table, SqlIndexColumns layout, SqlRowId row,
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> payload, SqlReadColumns? reads, CancellationToken token,
        TransactionSequence? targetWriter = null, bool counted = false)
    {
        if (!counted) { _metrics?.RecordRowRead(); }
        try
        {
            var reader = new DatabaseKeyReader(payload);
            var values = SqlRowCodec.DecodeColumns(ref reader, table, out int stored, this, targetWriter.HasValue, reads);
            if (reads is not { Count: 0 })
            {
                SqlIndexKeyEncoding.DecodeCoveredKey(key, table, layout.Keys, layout.Index.KeyOrders,
                    _catalog.DefaultCollation, values, reads, originals: true);
                if (stored < (reads?.End ?? table.Columns.Count) || table.HasVirtualColumns)
                { CompleteRow(table, values, _definitions.Get(table, token).MissingValues, stored, reads); }
            }
            if (targetWriter is { } writer) { row.Write(values, table.Columns.Count, writer); }
            RowDecoded?.Invoke(values);
            return values;
        }
        catch (Exception exception) when (exception is DatabaseTypeException or ArgumentException or OverflowException)
        { throw SqlRowVersions.Corrupt(table, row, ErrorMessages.CoveredIndexTupleInvalid, exception); }
    }

    private (SqlRowId Row, object?[] Values)? FetchClustered(SqlCatalogTable table, SqlReadColumns? reads,
        SqlRowId row, ReadOnlySpan<byte> key, TransactionSnapshot snapshot, SqlStatementContext statement,
        bool pinned, CancellationToken token, bool target = false)
    {
        statement.Metrics.RecordsExamined++;
        statement.Metrics.RecordIndexEntry(reads);
        statement.Metrics.RecordBaseFetch(reads);
        var main = table.ClusteredIndex!;
        if (!SqlRowVersions.TryRead(MainTree(table, main), snapshot, key, row, pinned, out var entry)) { return null; }
        return (row, DecodeClustered(table, _definitions.Get(table, token).GetIndex(main), row, key, entry.Payload.Span, reads, token,
            target ? entry.Version.Writer : null));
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
