using System;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Reads and writes stored table versions. A statement identifies a version by table and row.
/// </summary>
internal static class SqlRowVersions
{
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
        var (page, slot) = row.Unpack();
        return new(page, string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.UpsertLiveRowDamaged, table.Schema, table.Name, slot, (long)page));
    }

    internal static StorageCorruptionException Corrupt(SqlCatalogTable table, SqlRowId row, string message, Exception cause)
    {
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
