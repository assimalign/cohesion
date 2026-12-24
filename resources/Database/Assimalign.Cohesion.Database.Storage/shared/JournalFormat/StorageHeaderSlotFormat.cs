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
    internal const int AnchorCountOffset = 56;
    internal const int AnchorInlineOffset = 60;
    internal const int AnchorChainHeadOffset = 64;
    internal const int AnchorChainPagesOffset = 72;
    internal const int IdentityOffset = 80;
    internal const int HeaderSize = IdentityOffset + StorageFileHeader.ByteSize;

    internal const int InlineAnchorCapacity = (SlotSize - HeaderSize) / sizeof(long);
    internal const int AnchorEntriesOffset = Page.HeaderSize + 32;
    internal const int AnchorPageCapacity = (Page.Size - AnchorEntriesOffset) / sizeof(long);

    internal static int SlotOffset(int slot) => slot == 0 ? Slot0Offset : Slot1Offset;

    /// <summary>
    /// Reads one complete slot from page-zero bytes. A partial or invalid slot yields
    /// no fields. Storage verifies the referenced anchor pages during open.
    /// </summary>
    internal static bool TryReadSlot(ReadOnlySpan<byte> page0, int index,
        out (long Generation, long LsnFloor, long SequenceFloor, long TotalPageCount, long FreePageCount,
            long ModifiedAtUtcTicks, int AnchorCount, int AnchorInlineCount, long AnchorChainHead, int AnchorChainPageCount) fields)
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
        int count = BinaryPrimitives.ReadInt32LittleEndian(slot[AnchorCountOffset..]);
        int inline = BinaryPrimitives.ReadInt32LittleEndian(slot[AnchorInlineOffset..]);
        long head = BinaryPrimitives.ReadInt64LittleEndian(slot[AnchorChainHeadOffset..]);
        int pages = BinaryPrimitives.ReadInt32LittleEndian(slot[AnchorChainPagesOffset..]);
        int overflow = count - inline;
        bool consistent = generation > 0 && lsn >= 0 && sequence >= 0
            && inline >= 0 && inline <= InlineAnchorCapacity
            && overflow >= 0
            && pages == (overflow + AnchorPageCapacity - 1) / AnchorPageCapacity
            && (overflow == 0 ? head == 0 : head > 0)
            && (overflow == 0 || inline == InlineAnchorCapacity);
        if (!consistent) { return false; }

        fields = (generation, lsn, sequence,
            BinaryPrimitives.ReadInt64LittleEndian(slot[TotalPagesOffset..]),
            BinaryPrimitives.ReadInt64LittleEndian(slot[FreePagesOffset..]),
            BinaryPrimitives.ReadInt64LittleEndian(slot[ModifiedOffset..]),
            count, inline, head, pages);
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
