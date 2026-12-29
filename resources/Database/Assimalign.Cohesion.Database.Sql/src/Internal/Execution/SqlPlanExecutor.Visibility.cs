using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    /// <summary>
    /// Tells from a record's first bytes whether a statement has to decode it: the snapshot sees
    /// the version, or the bytes are not those of a version of the table and the decoder has to
    /// report the damage. A version is visible when the snapshot admits its writer and not its
    /// deleter: a visible tombstone reads as absence.
    /// </summary>
    private static bool MustDecode(ReadOnlySpan<byte> record, SqlCatalogTable table, TransactionSnapshot snapshot)
    {
        return !SqlRowCodec.TryReadStamps(record, table.ObjectId, out var writer, out var deleter) ||
            IsVisibleVersion(writer, deleter, snapshot);
    }

    private static bool IsVisibleVersion(TransactionSequence writer, TransactionSequence deleter, TransactionSnapshot snapshot)
        => snapshot.IsVisible(writer) && (deleter == TransactionSequence.None || !snapshot.IsVisible(deleter));

    /// <summary>
    /// Opens a scan over the table's record chain that returns only the records
    /// <see cref="MustDecode"/> asks for. A hidden version is counted and passed over without a
    /// copy of its record, so a table of old versions costs a reader the versions it can see. The
    /// token is read here for each of them, because the scan returns nothing in between.
    /// </summary>
    private StorageUnitIterator OpenVisibleVersions(SqlCatalogTable table, TransactionSnapshot snapshot,
        SqlStatementMetrics? metrics, CancellationToken cancellationToken)
    {
        return _storage.GetUnitIterator(table.ObjectId, SqlRowCodec.VersionPrefixSize, prefix =>
        {
            if (MustDecode(prefix, table, snapshot))
            {
                return true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (metrics is not null)
            {
                metrics.RecordBaseFetch();
                metrics.RecordsExamined++;
            }

            return false;
        });
    }

    // A rejected prefix has already passed the page sequence check. The iterator
    // advances past it even if a later slot overlaps a write. Accept only a defective
    // prefix, so the normal decoder can report corruption at its physical location.
    private void CountStoredRows(SqlSelectPlan scan, SqlAggregateAccumulator accumulator,
        SqlStatementContext statement, CancellationToken token)
    {
        var table = scan.Table;
        var metrics = statement.Metrics;
        var snapshot = statement.Snapshot;
        var work = metrics.Analysis(scan);
        scan.Source.Reads!.Close();
        if (FindCoveredAccess(scan.Source, null, token) is { FetchHeap: false } leaf)
        {
            var range = leaf.Tree.CountRange(snapshot, IndexKeyRange.All, int.MaxValue, int.MaxValue, token);
            if (range.IsComplete)
            {
                metrics.AccessPath = $"seek:{leaf.Seek.Index.Name}";
                metrics.RecordIndexEntry(scan.Source.Reads, range.Count);
                metrics.RecordsExamined += range.Count;
                if (work is not null) { work.Candidates += range.Count; }
                metrics.RecordRowRead(range.Count);
                SqlCountFunction.AddRow(accumulator, range.Count);
                _definitions.ObserveSelectRetention?.Invoke("group-input", true, 0);
                return;
            }
        }
        metrics.AccessPath = "scan";
        var defaults = _definitions.Get(table, token).MissingValues;
        using var iterator = _storage.GetUnitIterator(table.ObjectId, SqlRowCodec.VersionPrefixSize, prefix =>
        {
            token.ThrowIfCancellationRequested();
            if (!SqlRowCodec.TryReadStamps(prefix, table.ObjectId, out var writer, out var deleter)) { return true; }
            metrics.RecordBaseFetch(scan.Source.Reads);
            metrics.RecordsExamined++;
            if (work is not null) { work.Candidates++; }
            if (IsVisibleVersion(writer, deleter, snapshot))
            {
                metrics.RecordRowRead();
                SqlCountFunction.AddRow(accumulator);
            }
            return false;
        });
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            DecodeRow(unit.Data, unit.PageId, unit.SlotIndex, table, defaults, out _, out _, reads: scan.Source.Reads);
        }
        _definitions.ObserveSelectRetention?.Invoke("group-input", true, 0);
    }

    /// <summary>
    /// Scans the versions that at least one of two snapshots shows.
    /// </summary>
    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> ScanEither(SqlCatalogTable table,
        TransactionSnapshot first, TransactionSnapshot second, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var defaults = _definitions.Get(table, cancellationToken).MissingValues;
        var metrics = statement.Metrics;
        using var iterator = _storage.GetUnitIterator(table.ObjectId, SqlRowCodec.VersionPrefixSize, prefix =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            metrics.RecordBaseFetch();
            metrics.RecordsExamined++;
            return MustDecode(prefix, table, first) || MustDecode(prefix, table, second);
        });

        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            yield return ((unit.PageId, unit.SlotIndex), DecodeRow(unit.Data, unit.PageId, unit.SlotIndex, table, defaults, out _, out _));
        }
    }
}
