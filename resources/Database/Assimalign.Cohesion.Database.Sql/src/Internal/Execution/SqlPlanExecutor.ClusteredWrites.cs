using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private IndexKey RowKey(SqlCatalogTable table, object?[] values)
        => ClusteringKey(table, _definitions.Get(table).GetIndex(table.ClusteredIndex!), values);

    // Reserve a single range before apply. A planned insert eliminated by
    // a cascade can leave a gap, never a number for a later row to reuse.
    private void ReservePlanned(SqlCatalogTable table, int count, CancellationToken token,
        Dictionary<(ulong ObjectId, SqlRowId Row), SqlConstraintUpdate> updates)
    {
        if (count == 0 || table.ClusteredIndex is null) { return; }
        ulong first = _catalog.TakeRowNumbers(count, token);
        for (int i = 0; i < count; i++)
        {
            if (updates.TryGetValue((table.ObjectId, SqlRowId.Planned(i)), out var proposal))
            { SqlRowVersions.Identify(proposal.NewVersion, new(first + (ulong)i), 0); }
        }
    }

    private void ReservePlanned(SqlCatalogTable table, int count, CancellationToken token, List<SqlUpsertWrite> writes)
    {
        if (count == 0 || table.ClusteredIndex is null) { return; }
        ulong next = _catalog.TakeRowNumbers(count, token);
        foreach (var write in writes)
        {
            if (!write.OldRow.HasValue) { SqlRowVersions.Identify(write.Record, new(next++), 0); }
        }
    }

    private static Exception VersionConflict(SqlCatalogTable table, SqlRowId row, TransactionSequence other,
        bool codeSerialization, LockMode mode = LockMode.Exclusive)
    {
        var conflict = new SqlWriteConflictException(VersionConflictText(table, other), (table, row), mode);
        return codeSerialization ? SqlExecutionException.SerializationFailure(conflict) : conflict;
    }

    // Nothing is left under the key of a row that was deleted or has another clustering key now,
    // so nothing there names the transaction that did it.
    private static string VersionConflictText(SqlCatalogTable table, TransactionSequence other)
        => other == TransactionSequence.None
            ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.ClusteredRowGone, table.Schema, table.Name)
            : string.Format(CultureInfo.CurrentCulture, _errorExecutorEnsureLatestVersionFailure, table.Schema, table.Name, other);

    private bool HasLargeValues(SqlCatalogTable table)
        => _storage.GetOwnerPageCount(SqlStorage.LargeValueOwner(table.ObjectId)) != 0;

    // When a write can retire large values, take their pointers and the version from one entry.
    private bool TryFindForWrite(SqlCatalogTable table, SqlRowId row, ReadOnlySpan<byte> key, bool keep,
        out BTreeEntryVersion version, out ReadOnlyMemory<byte>? payload)
    {
        var tree = MainTree(table, table.ClusteredIndex!);
        if (keep && HasLargeValues(table))
        {
            bool found = tree.TryReadLive(key, row.Number, out var live);
            version = live.Version;
            payload = live.Payload;
            return found;
        }
        payload = null;
        return tree.TryFindLive(key, row.Number, out version);
    }

    // Until a checked version ends, the statement keeps what that takes, not the image of the row.
    private void KeepChecked(SqlStatementContext statement, SqlCatalogTable table, SqlRowId row, in BTreeEntry live)
        => KeepChecked(statement, row, live.Version, HasLargeValues(table) ? live.Payload : (ReadOnlyMemory<byte>?)null);

    private static SqlStatementReferences.CheckedRow KeepChecked(SqlStatementContext statement, SqlRowId row,
        BTreeEntryVersion version, ReadOnlyMemory<byte>? payload)
    {
        var pointers = payload is { } bytes ? SqlRowCodec.ReadPayloadPointers(bytes.Span) : null;
        return statement.References.CheckedRows.Entries[row] = new(version, pointers);
    }

    private void CheckSnapshotVersion(SqlCatalogTable table, SqlRowId row, ReadOnlySpan<byte> key,
        SqlStatementContext statement, bool codeSerialization = false, bool keep = false)
    {
        statement.Metrics.RecordRowRead();
        if (!TryFindForWrite(table, row, key, keep, out var version, out var payload) ||
            version.Writer != statement.Transaction.Sequence && !statement.Snapshot.IsVisible(version.Writer))
        {
            throw VersionConflict(table, row, version.Writer, codeSerialization);
        }
        if (keep) { KeepChecked(statement, row, version, payload); }
    }

    // A frame, a locked referential action or the upsert arbiter can already
    // have accepted a version newer than the statement snapshot.
    private void EnsureWriteVersion(SqlCatalogTable table, SqlRowId row, object?[] values,
        SqlStatementContext statement, bool codeSerialization = false)
    {
        if (table.ClusteredIndex is null)
        {
            EnsureLatestVersion(table, row, statement.Transaction.Sequence, codeSerialization);
            return;
        }
        if (!statement.References.CheckedRows.Entries.ContainsKey(row))
        {
            CheckSnapshotVersion(table, row, RowKey(table, values).Encoded.Span, statement, codeSerialization, keep: true);
        }
    }

    private void EnsureSeedVersion(SqlConstraintUpdate seed, Dictionary<SqlRowId, DmlAssociation>? associations,
        SqlStatementContext statement)
    {
        if (associations is not null && seed.Table.ClusteredIndex is not null)
        { CheckTargetWriter(seed.Table, associations[seed.Row], statement, codeSerialization: true); }
        else { EnsureWriteVersion(seed.Table, seed.Row, seed.OldValues, statement, codeSerialization: true); }
    }

    private void CheckTargetWriter(SqlCatalogTable table, DmlAssociation target, SqlStatementContext statement,
        bool codeSerialization = false)
    {
        if (table.ClusteredIndex is null)
        {
            EnsureLatestVersion(table, target.Row, statement.Transaction.Sequence, codeSerialization);
            if (ReadVersionStamps(table, target.Row).Writer != target.Writer)
            {
                throw new SqlWriteConflictException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.DmlTargetVersionChanged, table.Schema, table.Name));
            }
            return;
        }
        if (!statement.References.CheckedRows.Entries.TryGetValue(target.Row, out var row))
        {
            statement.Metrics.RecordRowRead();
            if (!TryFindForWrite(table, target.Row, RowKey(table, target.TargetValues).Encoded.Span,
                keep: true, out var version, out var payload))
            { throw VersionConflict(table, target.Row, default, codeSerialization); }
            row = KeepChecked(statement, target.Row, version, payload);
        }
        if (row.Version.Writer != target.Writer) { throw VersionConflict(table, target.Row, row.Version.Writer, codeSerialization); }
    }

    private enum EntryChange { Keep, Replace, RemoveAndInsert }

    // The same decision in both halves. A late index is rebuilt from new
    // rows alone. Its old entries must all end, including unchanged ones.
    private EntryChange ChangeFor(SqlCatalogTable table, SqlLiveIndex index, object?[] oldValues,
        object?[] values, IndexKey oldMain, IndexKey main, bool late, out uint documents)
    {
        documents = 0;
        if (index.Metadata.Posting is not null)
        {
            for (int i = 0; i < index.KeyOrdinals.Length; i++)
            {
                if (!SameCells(index.KeyOrdinals.AsSpan(i, 1), oldValues, values)) { documents |= 1u << i; }
            }
            return documents == 0 ? EntryChange.Keep : EntryChange.RemoveAndInsert;
        }
        bool moved = !oldMain.Encoded.Span.SequenceEqual(main.Encoded.Span);
        if (index.Metadata.IsRowNumber) { return moved ? EntryChange.Replace : EntryChange.Keep; }
        if (late && !index.Metadata.IsClustered) { return EntryChange.RemoveAndInsert; }
        if (index.Metadata.IsClustered) { return moved ? EntryChange.RemoveAndInsert : EntryChange.Replace; }
        if (!MatchesIndex(table, index.Metadata, oldValues, prepared: true) ||
            !MatchesIndex(table, index.Metadata, values, prepared: true))
        { return EntryChange.RemoveAndInsert; }

        var layout = _definitions.Get(table).GetIndex(index.Metadata);
        bool sameKeys = SameCells(layout.Keys, oldValues, values);
        if (!moved && sameKeys && SameCells(layout.Included, oldValues, values)) { return EntryChange.Keep; }
        var key = BuildIndexKey(table, index.KeyOrdinals, values, index.Metadata.KeyOrders);
        if (!sameKeys && !key.Encoded.Span.SequenceEqual(
            BuildIndexKeyUnchecked(table, index.KeyOrdinals, oldValues, index.Metadata.KeyOrders).Encoded.Span))
        { return EntryChange.RemoveAndInsert; }
        if (moved) { return EntryChange.Replace; }

        // Included columns and retained originals keep their exact spelling,
        // padding, scale and offset even when two keys compare equal.
        int prefix = sizeof(ushort) + main.Length;
        return BuildIndexPayload(table, index.Metadata, oldValues, key.Length, prefix).Span.SequenceEqual(
            BuildIndexPayload(table, index.Metadata, values, key.Length, prefix).Span)
            ? EntryChange.Keep : EntryChange.Replace;
    }

    private static bool SameCells(ReadOnlySpan<int> columns, object?[] before, object?[] after)
    {
        foreach (int ordinal in columns)
        {
            if (ReferenceEquals(before[ordinal], after[ordinal])) { continue; }
            if (before[ordinal] is SqlLargeValue old && after[ordinal] is SqlLargeValue value &&
                old.Pointer.Location == value.Pointer.Location) { continue; }
            return false;
        }
        return true;
    }

    private async ValueTask RemoveClusteredAsync(SqlStatementContext statement, StorageTransaction bracket,
        SqlCatalogTable table, SqlRowId row, object?[] values, List<SqlLiveIndex> indexes,
        (byte[] Record, object?[] Values)? replacement, CancellationToken token)
    {
        var locked = statement.References.CheckedRows;
        if (!locked.Entries.Remove(row, out var live)) { throw SqlRowVersions.MissingLiveRow(table, row); }
        var writer = statement.Transaction.Sequence;
        var ledger = statement.Coordinator.VersionStore;
        var oldKey = RowKey(table, values);
        IndexKey nextKey = default;
        if (replacement is { } next)
        {
            SqlRowVersions.Identify(next.Record, row, live.Version.Next(writer).Step);
            nextKey = SqlRowVersions.ClusteringKey(next.Record);
        }
        if (live.Pointers is { } pointers)
        {
            _storage.TombstoneLargeValues(bracket, table.ObjectId, pointers, replacement is null ? null
                : SqlRowCodec.ReadPayloadPointers(SqlRowVersions.PreparedPayload(replacement.Value.Record)), writer, ledger);
        }
        if (_catalog.HasIncomingDeferrableReferences(table))
        { RecordDeferredParentRemoval(statement, table, values, replacement?.Values, row, token); }
        foreach (var index in indexes)
        {
            if (!MatchesIndex(table, index.Metadata, values, prepared: true)) { continue; }
            uint documents = uint.MaxValue;
            if (replacement is { } update && ChangeFor(table, index, values, update.Values, oldKey, nextKey,
                locked.Late?.Contains(index) == true, out documents) != EntryChange.RemoveAndInsert) { continue; }
            if (index.Handle is PostingIndex posting)
            {
                await ChangePostingsAsync(table, statement, index, posting, values, row, false, token, documents).ConfigureAwait(false);
                continue;
            }
            var key = index.Metadata.IsClustered ? oldKey : index.Metadata.IsRowNumber ? IndexKey.FromUInt64(row.Number) :
                BuildIndexKeyUnchecked(table, index.KeyOrdinals, values, index.Metadata.KeyOrders);
            var tree = PartialNullKey(index.Metadata, index.KeyOrdinals, values)
                ? NullKeyDeleteIndex(index.Index, statement.Coordinator, table.ObjectId, index.Metadata.Name) : index.Index;
            var ended = await tree.DeleteAsync(statement.Transaction, key, row.Number, token).ConfigureAwait(false)
                ?? throw SqlRowVersions.MissingLiveRow(table, row);
            ((BTreeEntryUndo)index.Versions).RecordDeleted(ledger, key, row.Number, ended, writer);
        }
    }

    private async ValueTask<SqlRowId> AddClusteredAsync(SqlStatementContext statement, StorageTransaction bracket,
        List<SqlLiveIndex> indexes, SqlCatalogTable table, object?[] values, SqlRowId row, CancellationToken token,
        byte[]? record, ReadOnlyMemory<byte> payload, object?[]? before)
    {
        var writer = statement.Transaction.Sequence;
        var ledger = statement.Coordinator.VersionStore;
        var main = record is null ? RowKey(table, values) : SqlRowVersions.ClusteringKey(record);
        var previous = before is null ? default : RowKey(table, before);
        var locked = before is null && record is not null ? null : statement.References.CheckedRows;
        uint step;
        if (record is not null) { step = SqlRowVersions.Step(record); }
        else
        {
            if (!locked!.Entries.Remove(row, out var current)) { throw SqlRowVersions.MissingLiveRow(table, row); }
            step = current.Version.Step;
        }
        foreach (var index in indexes)
        {
            if (!MatchesIndex(table, index.Metadata, values, prepared: true)) { continue; }
            bool late = locked?.Late?.Contains(index) == true;
            uint documents = uint.MaxValue;
            var change = before is null ? EntryChange.RemoveAndInsert :
                ChangeFor(table, index, before, values, previous, main, late, out documents);
            if (change == EntryChange.Keep) { continue; }
            if (index.Handle is PostingIndex posting)
            {
                await ChangePostingsAsync(table, statement, index, posting, values, row, true, token, documents).ConfigureAwait(false);
                continue;
            }
            var key = index.Metadata.IsClustered ? main : index.Metadata.IsRowNumber ? IndexKey.FromUInt64(row.Number) :
                BuildIndexKey(table, index.KeyOrdinals, values, index.Metadata.KeyOrders);
            var undo = (BTreeEntryUndo)index.Versions;
            try
            {
                if (record is null && index.Metadata.IsClustered)
                {
                    await CheckLateKeyAsync(table, index.Index, key, row, statement.HeldSnapshot, token).ConfigureAwait(false);
                    continue;
                }
                var bytes = index.Metadata.IsClustered ? payload :
                    EntryPayload(table, index.Metadata, values, key.Length, record);
                if (change == EntryChange.Replace)
                {
                    var ended = await index.Index.ReplaceAsync(statement.Transaction, key, row.Number, step, bytes, token).ConfigureAwait(false);
                    undo.RecordDeleted(ledger, key, row.Number, ended, writer);
                }
                else if (late && index.Metadata.IsClustered || PartialNullKey(index.Metadata, index.KeyOrdinals, values))
                {
                    await index.Index.InsertVersionAsync(bracket, key, row.Number, writer, TransactionSequence.None,
                        step, bytes, token).ConfigureAwait(false);
                }
                else
                {
                    await index.Index.InsertAsync(statement.Transaction, key, row.Number, step,
                        bytes, statement.HeldSnapshot, token).ConfigureAwait(false);
                }
                undo.RecordCreated(ledger, key, row.Number, new(writer, step));
            }
            catch (IndexUniqueViolationException conflict) when (conflict.Deleter != TransactionSequence.None)
            {
                throw new TransactionAbortedException(string.Format(CultureInfo.CurrentCulture,
                    _errorExecutorEnsureLatestVersionFailure, table.Schema, table.Name, conflict.Deleter));
            }
            catch (IndexUniqueViolationException)
            {
                throw new SqlConstraintViolationException(index.Metadata.Name, $"{table.Schema}.{table.Name}", "UNIQUE",
                    SafeValue(index.KeyOrdinals.MapToArray(ordinal => values[ordinal])));
            }
        }
        return row;
    }

    private static async ValueTask CheckLateKeyAsync(SqlCatalogTable table, BTreeIndex tree, IndexKey key, SqlRowId row,
        TransactionSnapshot? held, CancellationToken token)
    {
        TransactionSequence hidden = default;
        await using var cursor = tree.OpenVersionCursor(new(key, key, IsEndInclusive: true), cancellationToken: token);
        while (await cursor.MoveNextAsync(token).ConfigureAwait(false))
        {
            var deleter = cursor.CurrentDeleter;
            if (deleter == TransactionSequence.None)
            {
                if (cursor.CurrentEntryReference != row.Number) { throw new IndexUniqueViolationException(tree.Name, key); }
            }
            else if (held is not null && held.IsVisible(cursor.CurrentVersion.Writer) && !held.IsVisible(deleter)) { hidden = deleter; }
        }
        if (hidden != TransactionSequence.None)
        {
            throw new TransactionAbortedException(string.Format(CultureInfo.CurrentCulture,
                _errorExecutorEnsureLatestVersionFailure, table.Schema, table.Name, hidden));
        }
    }
}
