using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlStorage
{
    // A column value that does not fit in its row is a chain of linked chunk records in a page
    // chain of its own, beside the table's. A chunk carries a version stamp like a row, so undo,
    // savepoints, recovery and the purge treat it as one more record of the transaction:
    // stamp (16), checksum of the whole value (4), bytes left from this chunk on (4), next chunk (8).
    private const int chunkHeader = RecordVersionStamp.HeaderSize + sizeof(uint) + sizeof(int) + sizeof(ulong);
    internal const int LargeValueChunkCapacity = SlottedPage.MaxRecordSize - chunkHeader;

    /// <summary>
    /// Raised before a stored value's chunks are read, with its table's object id. Tests count it.
    /// </summary>
    internal Action<ulong>? LargeValueReading { get; set; }

    /// <summary>
    /// Gets the page owner of a table's large values. Object ids are counted up from one, so the
    /// top bit is free, and a table that gets a new object id gets a new owner for its values too.
    /// </summary>
    internal static ulong LargeValueOwner(ulong tableObjectId) => tableObjectId | (1UL << 63);

    /// <summary>
    /// Stores the row component of a large value.
    /// </summary>
    /// <param name="transaction">The statement's storage bracket.</param>
    /// <param name="tableObjectId">The table of the row that gets the pointer.</param>
    /// <param name="value">The component.</param>
    /// <param name="checksum">The component's CRC-32C.</param>
    /// <param name="writer">The writing transaction.</param>
    /// <param name="versions">The ledger that undoes the write, or null as for <c>InsertVersion</c>.</param>
    /// <returns>The packed location of the first chunk.</returns>
    internal ulong InsertLargeValue(StorageTransaction transaction, ulong tableObjectId, ReadOnlySpan<byte> value, uint checksum,
        TransactionSequence writer, RecordSpaceVersionStore? versions)
    {
        ulong owner = LargeValueOwner(tableObjectId);
        var buffer = new byte[Math.Min(value.Length, LargeValueChunkCapacity) + chunkHeader];
        RecordVersionStamp.WriteWriter(buffer, writer);
        var header = buffer.AsSpan(RecordVersionStamp.HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header, checksum);

        // The last chunk comes first, so each one names a chunk that is already stored.
        ulong next = 0;
        for (int offset = (value.Length - 1) / LargeValueChunkCapacity * LargeValueChunkCapacity; offset >= 0; offset -= LargeValueChunkCapacity)
        {
            int size = Math.Min(LargeValueChunkCapacity, value.Length - offset);
            BinaryPrimitives.WriteInt32LittleEndian(header[sizeof(uint)..], value.Length - offset);
            BinaryPrimitives.WriteUInt64LittleEndian(header[(sizeof(uint) + sizeof(int))..], next);
            value.Slice(offset, size).CopyTo(buffer.AsSpan(chunkHeader));
            var chunk = InsertRow(transaction, owner, buffer.AsSpan(0, chunkHeader + size));
            versions?.RecordCreated(writer, chunk.PageId, chunk.SlotIndex);
            next = SqlStorage.PackLocation(chunk.PageId, chunk.SlotIndex);
        }
        return next;
    }

    /// <summary>
    /// Reads the row component of a large value.
    /// </summary>
    /// <param name="tableObjectId">The table of the row that holds the pointer.</param>
    /// <param name="location">The packed location of the first chunk.</param>
    /// <param name="length">The component's length in bytes.</param>
    /// <param name="checksum">The component's CRC-32C.</param>
    /// <returns>
    /// The component, or null when a chunk is missing or is not this value's. That is damage, unless
    /// the row is a deleted version whose values the purge already removed.
    /// </returns>
    internal byte[]? ReadLargeValue(ulong tableObjectId, ulong location, int length, uint checksum)
    {
        LargeValueReading?.Invoke(tableObjectId);
        byte[]? value = null;
        for (int offset = 0; offset < length; offset += LargeValueChunkCapacity)
        {
            if (!TryReadChunk(tableObjectId, checksum, location, length - offset, out var chunk, out location)) { return null; }
            // The first chunk confirms the length before it sizes a buffer.
            value ??= new byte[length];
            chunk.Span[chunkHeader..].CopyTo(value.AsSpan(offset));
        }
        return value is not null && Crc32C.Compute(value) == checksum ? value : null;
    }

    /// <summary>
    /// Stamps the deleter on the chunks of one value. A chunk that is missing ends the walk without
    /// an error, so a damaged row can be deleted.
    /// </summary>
    /// <param name="transaction">The statement's storage bracket.</param>
    /// <param name="tableObjectId">The table of the row that holds the pointer.</param>
    /// <param name="location">The packed location of the first chunk.</param>
    /// <param name="length">The component's length in bytes.</param>
    /// <param name="checksum">The component's CRC-32C.</param>
    /// <param name="deleter">The deleting transaction.</param>
    /// <param name="versions">The ledger that undoes the stamps.</param>
    internal void TombstoneLargeValue(StorageTransaction transaction, ulong tableObjectId, ulong location, int length, uint checksum,
        TransactionSequence deleter, RecordSpaceVersionStore versions)
    {
        for (int remaining = length; remaining > 0; remaining -= LargeValueChunkCapacity)
        {
            var (page, slot) = SqlStorage.UnpackLocation(location);
            if (!TryReadChunk(tableObjectId, checksum, location, remaining, out var chunk, out location)) { return; }
            UpdateRow(transaction, page, slot, RecordVersionStamp.WithDeleter(chunk.Span, deleter));
            versions.RecordTombstoned(deleter, page, slot);
        }
    }

    // The pointer's row decided visibility. The bytes of a chunk never change after its insert,
    // only its deleter does, so a reader that sees the row reads them whatever the stamp says.
    private bool TryReadChunk(ulong tableObjectId, uint checksum, ulong location, int remaining,
        out ReadOnlyMemory<byte> chunk, out ulong next)
    {
        next = 0;
        var (page, slot) = SqlStorage.UnpackLocation(location);
        if (!TryReadRecord(page, slot, LargeValueOwner(tableObjectId), out chunk) ||
            chunk.Length != chunkHeader + Math.Min(remaining, LargeValueChunkCapacity))
        {
            return false;
        }
        var header = chunk.Span[RecordVersionStamp.HeaderSize..];
        next = BinaryPrimitives.ReadUInt64LittleEndian(header[(sizeof(uint) + sizeof(int))..]);
        return BinaryPrimitives.ReadUInt32LittleEndian(header) == checksum &&
            BinaryPrimitives.ReadInt32LittleEndian(header[sizeof(uint)..]) == remaining &&
            (next == 0) == (remaining <= LargeValueChunkCapacity);
    }
}
