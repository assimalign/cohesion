using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// Page one is Storage's initial owner-zero data page. Only this fixed record lives there.
/// Zero stamps keep the record itself out of logical undo and pruning. Its totals cover
/// every physically present version without a deleter, including in-flight changes.
/// </summary>
internal static class KeyValueStatisticsRecord
{
    private static readonly PageId _page = (PageId)1L;
    private const int countOffset = RecordVersionStamp.HeaderSize;
    private const int bytesOffset = countOffset + sizeof(long);
    private const int size = bytesOffset + sizeof(long);

    internal static void Initialize(KeyValueStorage storage, StorageTransaction bracket)
    {
        // A crash after the root bracket but before registration can repeat bootstrap.
        if (storage.TryReadRecord(_page, 0, 0, out _))
        {
            Read(storage);
            return;
        }

        var location = storage.InsertEntry(bracket, new byte[size]);
        if (location.PageId != _page || location.SlotIndex != 0)
        {
            throw new StorageCorruptionException(_page, ErrorMessages.StatisticsRecordInvalid);
        }
    }

    internal static (long Entries, long Bytes) Read(KeyValueStorage storage)
    {
        if (!storage.TryReadRecord(_page, 0, 0, out var record))
        {
            throw new StorageCorruptionException(_page, ErrorMessages.StatisticsRecordInvalid);
        }

        return Decode(record.Span);
    }

    private static (long Entries, long Bytes) Decode(ReadOnlySpan<byte> record)
    {
        if (record.Length != size || record[..countOffset].ContainsAnyExcept((byte)0))
        {
            throw new StorageCorruptionException(_page, ErrorMessages.StatisticsRecordInvalid);
        }

        long entries = BinaryPrimitives.ReadInt64LittleEndian(record[countOffset..]);
        long bytes = BinaryPrimitives.ReadInt64LittleEndian(record[bytesOffset..]);
        if (entries < 0 || bytes < entries || (entries == 0 && bytes != 0))
        {
            throw new StorageCorruptionException(_page, ErrorMessages.StatisticsRecordInvalid);
        }

        return (entries, bytes);
    }

    internal static void Add(KeyValueStorage storage, StorageTransaction bracket, long entries, long bytes)
    {
        if (entries == 0 && bytes == 0) { return; }

        // The statement, undo or recovery bracket already excludes competing mutations.
        using var handle = storage.OpenPageForWrite(bracket, _page);
        var page = new SlottedPage(handle.Page);
        Span<byte> record = stackalloc byte[size];
        if (handle.Page.Type != PageType.Data || handle.Page.OwnerId != 0 || page.SlotCount != 1
            || page.GetSlotLength(0) != size || page.ReadSlot(0, record) != size)
        {
            throw new StorageCorruptionException(_page, ErrorMessages.StatisticsRecordInvalid);
        }

        var before = Decode(record);
        BinaryPrimitives.WriteInt64LittleEndian(record[countOffset..], checked(before.Entries + entries));
        BinaryPrimitives.WriteInt64LittleEndian(record[bytesOffset..], checked(before.Bytes + bytes));
        page.UpdateSlot(0, record);
        handle.MarkDirty();
    }

    // The version store calls the same adapter during logical rollback, recovery and purge.
    // Removing a tombstoned version does nothing. Undoing its tombstone brings it back.
    internal static void Adjust(KeyValueStorage storage, StorageTransaction bracket, PageId page, int slot,
        ReadOnlySpan<byte> record, int direction)
    {
        try
        {
            KeyValueRecordCodec.Decode(record, out var key, out var value, out _, out _);
            Add(storage, bracket, direction, direction * (key.Length + value.Length));
        }
        catch (DatabaseTypeException defect)
        {
            throw new StorageCorruptionException(page, slot, string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.StoredEntryDecodeFailed, defect.Message), defect);
        }
    }
}
