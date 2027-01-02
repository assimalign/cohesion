using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Storage.Units;

// Deviates from the repo RootNamespace rule: Storage and the models compile the same
// header slot codec to verify checkpoint generations before a storage is open.
namespace Assimalign.Cohesion.Database.Storage.Internal;

/// <summary>
/// The fixed layout and verification rules for each checkpoint slot on page zero.
/// </summary>
internal static class StorageHeaderSlotFormat
{
    internal const int SlotSize = 3584;
    internal const int Slot0Offset = 512;
    internal const int Slot1Offset = Page.Size - SlotSize;

    internal const int MagicValue = 0x544F4C53; // "SLOT"
    internal const int MagicOffset = 0;
    internal const int ChecksumOffset = 4;
    internal const int GenerationOffset = 8;
    internal const int LsnFloorOffset = 16;
    internal const int SequenceFloorOffset = 24;
    internal const int TotalPagesOffset = 32;
    internal const int FreePagesOffset = 40;
    internal const int ModifiedOffset = 48;
    internal const int RedoLsnOffset = 56;
    internal const int RedoPositionOffset = 64;
    internal const int RedoNumberOffset = 72;
    internal const int IdentityOffset = 80;

    internal static int SlotOffset(int slot) => slot == 0 ? Slot0Offset : Slot1Offset;

    /// <summary>
    /// Reads one complete slot from page-zero bytes. A partial or invalid slot yields
    /// no fields.
    /// </summary>
    internal static bool TryReadSlot(ReadOnlySpan<byte> page0, int index,
        out (long Generation, long LsnFloor, long SequenceFloor, long TotalPageCount, long FreePageCount,
            long ModifiedAtUtcTicks, long RedoLsn, long RedoOffset, uint RedoNumber) fields)
    {
        fields = default;
        int offset = SlotOffset(index);
        if (index is < 0 or > 1 || page0.Length < offset + SlotSize) { return false; }

        var slot = page0.Slice(offset, SlotSize);
        if (BinaryPrimitives.ReadInt32LittleEndian(slot[MagicOffset..]) != MagicValue ||
            BinaryPrimitives.ReadUInt32LittleEndian(slot[ChecksumOffset..]) != ComputeSlotChecksum(slot))
        {
            return false;
        }

        long generation = BinaryPrimitives.ReadInt64LittleEndian(slot[GenerationOffset..]);
        long lsn = BinaryPrimitives.ReadInt64LittleEndian(slot[LsnFloorOffset..]);
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(slot[SequenceFloorOffset..]);
        long redoLsn = BinaryPrimitives.ReadInt64LittleEndian(slot[RedoLsnOffset..]);
        long redoOffset = BinaryPrimitives.ReadInt64LittleEndian(slot[RedoPositionOffset..]);
        uint redoNumber = BinaryPrimitives.ReadUInt32LittleEndian(slot[RedoNumberOffset..]);
        if (generation <= 0 || sequence < 0 || redoLsn < 0 || lsn < redoLsn || redoOffset < 0 ||
            (redoLsn == 0 && (redoOffset != 0 || redoNumber != 0)))
        {
            return false;
        }

        fields = (generation, lsn, sequence,
            BinaryPrimitives.ReadInt64LittleEndian(slot[TotalPagesOffset..]),
            BinaryPrimitives.ReadInt64LittleEndian(slot[FreePagesOffset..]),
            BinaryPrimitives.ReadInt64LittleEndian(slot[ModifiedOffset..]),
            redoLsn, redoOffset, redoNumber);
        return true;
    }

    internal static uint ComputeSlotChecksum(ReadOnlySpan<byte> slot)
    {
        uint state = Crc32C.Begin();
        state = Crc32C.Append(state, slot[..ChecksumOffset]);
        state = Crc32C.AppendZeros(state, sizeof(uint));
        state = Crc32C.Append(state, slot[(ChecksumOffset + sizeof(uint))..SlotSize]);
        return Crc32C.Finalize(state);
    }
}
