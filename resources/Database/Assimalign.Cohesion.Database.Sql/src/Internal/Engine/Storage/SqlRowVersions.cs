using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Reads and writes stored table versions. A clustered version also has a writer and step.
/// </summary>
internal static class SqlRowVersions
{
    // Only a prepared clustered version has this temporary header. One array keeps its
    // number, key and payload together until apply. The high bit distinguishes staged
    // components even when the entire image would fit on a record page.
    private const int stepOffset = sizeof(ulong) + sizeof(ushort);
    internal const int HeaderSize = stepOffset + sizeof(uint);
    private const int stagedFlag = 1 << 15;

    internal static void WriteKey(Span<byte> image, IndexKey key, bool staged)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(image[sizeof(ulong)..], (ushort)(key.Length | (staged ? stagedFlag : 0)));
        BinaryPrimitives.WriteUInt32LittleEndian(image[stepOffset..], 0);
        key.Encoded.Span.CopyTo(image[HeaderSize..]);
    }

    internal static bool IsStaged(byte[] image) => (image[stepOffset - 1] & 128) != 0;

    internal static void Identify(byte[] image, SqlRowId row, uint step)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(image, row.Number);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(stepOffset), step);
    }

    internal static uint Step(byte[] image) => BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(stepOffset));

    internal static ReadOnlySpan<byte> PreparedPayload(byte[] image)
    {
        ReadOnlySpan<byte> record = IsStaged(image) ? new SqlStagedRow(image).Record : image;
        return record[(HeaderSize + ClusteringKey(image).Length)..];
    }

    internal static IndexKey ClusteringKey(byte[] image)
        => new(image.AsMemory(HeaderSize, BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(sizeof(ulong))) & ~stagedFlag));

    internal static void Reserve(SqlCatalog catalog, SqlCatalogTable table,
        List<(byte[] Record, object?[] Values)> rows, System.Threading.CancellationToken token)
    {
        if (table.ClusteredIndex is null || rows.Count == 0) { return; }
        ulong next = catalog.TakeRowNumbers(rows.Count, token);
        foreach (var row in rows) { BinaryPrimitives.WriteUInt64LittleEndian(row.Record, next++); }
    }

    internal static SqlRowId PrepareClustered(SqlStorage storage, SqlCatalogTable table, StorageTransaction bracket,
        byte[] image, SqlStatementContext statement, out ReadOnlyMemory<byte> payload)
    {
        int length = IsStaged(image) ? storage.StoreLargeValues(bracket, table.ObjectId, image,
            statement.Transaction.Sequence, statement.Coordinator.VersionStore) : image.Length;
        int offset = HeaderSize + ClusteringKey(image).Length;
        payload = image.AsMemory(offset, length - offset);
        var row = new SqlRowId(BinaryPrimitives.ReadUInt64LittleEndian(image));
        if (row.Number == 0 || !row.IsStored) { throw new InvalidOperationException(); }
        return row;
    }

    internal static ReadOnlyMemory<byte> SecondaryPayload(SqlCatalogTable table, int keyBytes, IndexKey clustering,
        ReadOnlyMemory<byte> included)
    {
        int length = sizeof(ushort) + clustering.Length + included.Length;
        int limit = BTreeIndex.MaxPayloadLength(keyBytes);
        if (length > limit) { throw SqlEvaluationException.RowTooLarge($"{table.Schema}.{table.Name}", length, limit); }
        var payload = new byte[length];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)clustering.Length);
        clustering.Encoded.Span.CopyTo(payload.AsSpan(sizeof(ushort)));
        included.Span.CopyTo(payload.AsSpan(sizeof(ushort) + clustering.Length));
        return payload;
    }

    internal static ReadOnlySpan<byte> ReadClusteringKey(ReadOnlySpan<byte> payload)
    {
        if (payload.Length >= sizeof(ushort))
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(payload);
            if (length is > 0 and <= BTreeIndex.MaxKeyLength && length <= payload.Length - sizeof(ushort))
            { return payload.Slice(sizeof(ushort), length); }
        }
        throw new StorageCorruptionException(default, ErrorMessages.CoveredIndexTupleInvalid);
    }

    internal static bool TryRead(BTreeIndex main, TransactionSnapshot snapshot, ReadOnlySpan<byte> key,
        SqlRowId row, bool pinned, out BTreeEntry entry)
    {
        if (main.TryReadVisible(snapshot, key, row.Number, out entry)) { return true; }
        if (!pinned) { return false; }
        throw new StorageCorruptionException(default, string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.ClusteredRowMissing, main.Name, row.Number));
    }

    // Pass the predicate to storage so rejected versions never leave the page.
    internal static Cursor Scan(SqlStorage storage, SqlCatalogTable table, StorageUnitFilter? accept = null)
        => new(accept is null ? storage.GetUnitIterator(table.ObjectId)
            : storage.GetUnitIterator(table.ObjectId, SqlRowCodec.VersionPrefixSize, accept));

    internal readonly struct Cursor : IDisposable
    {
        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        private readonly StorageUnitIterator _iterator;

        internal Cursor(StorageUnitIterator iterator) => _iterator = iterator;

        // COPY tests measure the pages visited by the underlying scan.
        internal void Observe(Action<StorageUnitIterator>? observer) => observer?.Invoke(_iterator);

        internal bool MoveNext() => _iterator.MoveNext();

        internal (SqlRowId Row, ReadOnlyMemory<byte> Data) Current
        {
            get
            {
                var unit = _iterator.Current;
                return (SqlRowId.Stored(unit.PageId, unit.SlotIndex), unit.Data);
            }
        }

        public void Dispose() => _iterator.Dispose();
    }

    // An index entry can outlive its row. A retained version, in contrast, must still be there.
    internal static bool TryRead(SqlStorage storage, SqlCatalogTable table, SqlRowId row, out ReadOnlyMemory<byte> record)
    {
        var (page, slot) = row.Unpack();
        return storage.TryReadRecord(page, slot, table.ObjectId, out record);
    }

    internal static ReadOnlyMemory<byte> Read(SqlStorage storage, SqlCatalogTable table, SqlRowId row)
    {
        var (page, slot) = row.Unpack();
        return storage.ReadRow(page, slot);
    }

    internal static bool TryReadPrefix(SqlStorage storage, SqlCatalogTable table, SqlRowId row, Span<byte> prefix, out int length)
    {
        var (page, slot) = row.Unpack();
        return storage.TryReadRecordPrefix(page, slot, table.ObjectId, prefix, out length);
    }

    internal static (TransactionSequence Writer, TransactionSequence Deleter) ReadStamps(
        SqlStorage storage, SqlCatalogTable table, SqlRowId row)
    {
        Span<byte> stamps = stackalloc byte[SqlRowCodec.StampHeaderSize];
        if (TryReadPrefix(storage, table, row, stamps, out int length) && length == stamps.Length)
        {
            return SqlRowCodec.ReadStamps(stamps);
        }

        // The full read distinguishes a missing version from a damaged live record.
        return ReadStamps(table, row, Read(storage, table, row).Span);
    }

    internal static (TransactionSequence Writer, TransactionSequence Deleter) ReadStamps(
        SqlCatalogTable table, SqlRowId row, ReadOnlySpan<byte> record)
    {
        if (record.Length < SqlRowCodec.StampHeaderSize)
        {
            var (page, slot) = row.Unpack();
            throw new StorageCorruptionException(page, string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.EnsureSnapshotSeesCascadeRowFailure2, slot, (long)page, table.Schema, table.Name,
                record.Length, SqlRowCodec.StampHeaderSize));
        }
        return SqlRowCodec.ReadStamps(record);
    }

    internal static StorageCorruptionException MissingLiveRow(SqlCatalogTable table, SqlRowId row)
    {
        if (table.ClusteredIndex is { } main)
        {
            return new(default, string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ClusteredRowMissing, main.Name, row.Number));
        }
        var (page, slot) = row.Unpack();
        return new(page, string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.UpsertLiveRowDamaged, table.Schema, table.Name, slot, (long)page));
    }

    internal static StorageCorruptionException Corrupt(SqlCatalogTable table, SqlRowId row, string message, Exception cause)
    {
        if (table.ClusteredIndex is not null) { return new(default, message, cause); }
        var (page, slot) = row.Unpack();
        return new(page, slot, message, cause);
    }

    internal static LockResource Lock(SqlCatalogTable table, SqlRowId row)
        => LockResource.Entry(table.ObjectId, row.Number);

    // Unpublished tables are reclaimed whole and need no ledger.
    internal static SqlRowId Insert(SqlStorage storage, SqlCatalogTable table, StorageTransaction bracket, byte[] record,
        RecordSpaceVersionStore? versions = null, SqlRowId? replaces = null)
    {
        var row = storage.InsertVersion(bracket, table.ObjectId, record, versions, out var writer);
        if (replaces is { } previous)
        {
            storage.RowVersionLinks.Add(previous, row, writer);
        }
        return row;
    }

    internal static void End(SqlStorage storage, SqlCatalogTable table, SqlRowId row, StorageTransaction bracket,
        TransactionSequence deleter, RecordSpaceVersionStore versions, byte[]? replacement)
    {
        var (page, slot) = row.Unpack();
        var current = storage.ReadRow(page, slot);
        storage.UpdateRow(bracket, page, slot, SqlRowCodec.WithDeleter(current.Span, deleter));
        // A DELETE after a failed UPDATE by the same writer must not reuse the failed link.
        storage.RowVersionLinks.Forget(row, deleter);
        versions.RecordTombstoned(deleter, page, slot);
        storage.TombstoneLargeValues(bracket, table.ObjectId, current.Span, replacement, deleter, versions);
    }

    internal static bool TryGetSuccessor(SqlStorage storage, SqlCatalogTable table, SqlRowId row,
        TransactionSequence deleter, out SqlRowId successor)
        => storage.RowVersionLinks.TryGet(row, deleter, out successor);
}
