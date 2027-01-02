using System;
using System.Buffers.Binary;
using System.Text;

namespace Assimalign.Cohesion.Database.Storage.Internal;

using Assimalign.Cohesion.Database.Storage.Units;

using SlotFormat = Assimalign.Cohesion.Database.Storage.Internal.StorageHeaderSlotFormat;

/// <summary>
/// Composition and validation of the identity block and the two alternating slots on page 0.
/// See <see cref="StorageFileHeader"/> for the page diagram.
/// </summary>
/// <remarks>
/// <para>
/// <b>Header slots.</b> Each slot is 3,584 bytes, seven 512-byte sectors that share no
/// sector with the other slot or the identity block, and each lies inside one 4 KiB block.
/// A slot write rewrites only its own bytes. Its layout: magic (0), CRC-32C over the slot
/// with the checksum field zero (4), generation (8), LSN floor (16), sequence floor (24),
/// page count (32), free page count (40), modified time (48), redo LSN (56),
/// logical position (64), starting piece number (72) and a copy of the identity (80).
/// </para>
/// <para>
/// <b>Why each slot copies the identity block.</b> Slot 0 shares its 4 KiB block with the
/// identity block. The torn-write model is old-or-new per 512-byte sector, but a drive with
/// 4 KiB physical sectors that emulates 512-byte ones (512e) rewrites a slot-0 write as a
/// read-modify-write of the whole physical sector, and power lost during it can leave the
/// identity block unreadable too. Each slot therefore carries everything open needs, as each of
/// Voron's header files does (<c>src/Voron/Impl/FileHeaders/HeaderAccessor.cs:71-86</c>): when
/// the identity block fails its checksum or its magic, open takes the identity from the newest
/// valid slot, and the next write to slot 0 rewrites the whole block.
/// </para>
/// </remarks>
internal static class StorageHeaderPage
{
    /// <summary>
    /// The offset of <see cref="StorageFileHeader"/> in page 0.
    /// </summary>
    internal const int IdentityOffset = Page.HeaderSize;

    /// <summary>
    /// The offset of <see cref="StorageFileHeader.Magic"/> in page 0, the same in every storage format.
    /// </summary>
    internal const int MagicOffset = IdentityOffset;

    /// <summary>
    /// The offset of <see cref="StorageFileHeader.FormatVersion"/> in page 0, the same in every storage format.
    /// </summary>
    internal const int FormatVersionOffset = IdentityOffset + sizeof(int);

    // Offsets inside the identity block (StorageFileHeader's field offsets).
    private const int blockMagicOffset = 0;
    private const int blockFormatVersionOffset = 4;
    private const int blockPageSizeOffset = 8;
    private const int blockModelOffset = 12;
    private const int blockStorageIdOffset = 16;
    private const int blockCreatedOffset = 32;
    private const int blockNameOffset = 40;
    private const int blockChecksumOffset = 168;
    private const int nameCapacity = 128;

    /// <summary>
    /// The size of one header slot.
    /// </summary>
    internal const int SlotSize = SlotFormat.SlotSize;

    /// <summary>
    /// The offset of header slot 0 in page 0.
    /// </summary>
    internal const int Slot0Offset = SlotFormat.Slot0Offset;

    /// <summary>
    /// The offset of header slot 1 in page 0.
    /// </summary>
    internal const int Slot1Offset = SlotFormat.Slot1Offset;

    /// <summary>
    /// The size of page 0's leading 4 KiB block — the page header, the identity block and slot
    /// 0 — which a write to slot 0 rewrites whole when the identity block needs restoring.
    /// </summary>
    internal const int LeadingBlockSize = Slot0Offset + SlotSize;

    /// <summary>
    /// Gets the offset of a header slot in page 0.
    /// </summary>
    internal static int SlotOffset(int slot) => SlotFormat.SlotOffset(slot);

    /// <summary>
    /// Composes a new identity block (<see cref="StorageFileHeader"/>) with its checksum.
    /// </summary>
    /// <param name="block">The <see cref="StorageFileHeader.ByteSize"/> bytes to compose.</param>
    internal static void ComposeIdentity(Span<byte> block, StorageId id, Name name, StorageModel model, long createdAtUtcTicks)
    {
        block = block[..StorageFileHeader.ByteSize];
        block.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(block[blockMagicOffset..], StorageFileHeader.ExpectedMagic);
        BinaryPrimitives.WriteInt32LittleEndian(block[blockFormatVersionOffset..], StorageFileHeader.CurrentFormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(block[blockPageSizeOffset..], Page.Size);
        BinaryPrimitives.WriteInt32LittleEndian(block[blockModelOffset..], (int)model);
        ((Guid)id).TryWriteBytes(block.Slice(blockStorageIdOffset, 16));
        BinaryPrimitives.WriteInt64LittleEndian(block[blockCreatedOffset..], createdAtUtcTicks);

        string? text = (string?)name;
        if (!string.IsNullOrEmpty(text))
        {
            byte[] encoded = Encoding.UTF8.GetBytes(text);
            encoded.AsSpan(0, Math.Min(encoded.Length, nameCapacity)).CopyTo(block[blockNameOffset..]);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(block[blockChecksumOffset..], ComputeIdentityChecksum(block));
    }

    /// <summary>
    /// Composes the start of page 0 up to slot 0: the page header (never checksummed: page 0
    /// never passes through the buffer pool), the identity block, and zeros up to slot 0.
    /// </summary>
    /// <param name="page0">At least <see cref="Slot0Offset"/> bytes of page 0.</param>
    /// <param name="identity">The identity block.</param>
    internal static void ComposePageStart(Span<byte> page0, ReadOnlySpan<byte> identity)
    {
        page0[..Slot0Offset].Clear();
        BinaryPrimitives.WriteInt64LittleEndian(page0, 0L); // page id
        page0[Page.TypeFieldOffset] = (byte)PageType.FileHeader;
        identity[..StorageFileHeader.ByteSize].CopyTo(page0[IdentityOffset..]);
    }

    /// <summary>
    /// Gets the identity block of page 0.
    /// </summary>
    internal static ReadOnlySpan<byte> IdentityBlock(ReadOnlySpan<byte> page0)
        => page0.Slice(IdentityOffset, StorageFileHeader.ByteSize);

    /// <summary>
    /// Reads the magic number and format version from raw page-0 bytes, at the offsets every
    /// storage format shares, before anything is verified.
    /// </summary>
    internal static (int Magic, int FormatVersion) ReadFormat(ReadOnlySpan<byte> page0)
        => ReadIdentityFormat(IdentityBlock(page0));

    /// <summary>
    /// Reads the magic number and format version of an identity block, before anything is
    /// verified.
    /// </summary>
    internal static (int Magic, int FormatVersion) ReadIdentityFormat(ReadOnlySpan<byte> identity)
        => (BinaryPrimitives.ReadInt32LittleEndian(identity[blockMagicOffset..]),
            BinaryPrimitives.ReadInt32LittleEndian(identity[blockFormatVersionOffset..]));

    /// <summary>
    /// Verifies an identity block's checksum.
    /// </summary>
    internal static bool VerifyIdentity(ReadOnlySpan<byte> identity)
        => BinaryPrimitives.ReadUInt32LittleEndian(identity[blockChecksumOffset..]) == ComputeIdentityChecksum(identity);

    /// <summary>
    /// Reads the storage identifier and name from a verified identity block.
    /// </summary>
    internal static (StorageId Id, Name Name) ReadIdentity(ReadOnlySpan<byte> identity)
    {
        var id = (StorageId)new Guid(identity.Slice(blockStorageIdOffset, 16));
        var nameBytes = identity.Slice(blockNameOffset, nameCapacity);
        int length = nameBytes.IndexOf((byte)0);
        if (length < 0)
        {
            length = nameCapacity;
        }

        Name name = StorageNameEncoding.Decode(nameBytes[..length], (PageId)0L);
        return (id, name);
    }

    /// <summary>
    /// Gets the copy of the identity block a verified header slot carries.
    /// </summary>
    internal static ReadOnlySpan<byte> SlotIdentity(ReadOnlySpan<byte> slot)
        => slot.Slice(SlotFormat.IdentityOffset, StorageFileHeader.ByteSize);

    /// <summary>
    /// Writes the new generation and a copy of the identity, checksummed together.
    /// </summary>
    internal static void WriteSlot(Span<byte> slot, StorageHeaderSlot state, ReadOnlySpan<byte> identity)
    {
        if (identity.Length != StorageFileHeader.ByteSize)
        {
            throw new ArgumentException(ErrorMessages.StorageHeaderPageWriteSlotArgument2, nameof(identity));
        }

        slot = slot[..SlotSize];
        slot.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(slot[SlotFormat.MagicOffset..], SlotFormat.MagicValue);
        BinaryPrimitives.WriteInt64LittleEndian(slot[SlotFormat.GenerationOffset..], state.Generation);
        BinaryPrimitives.WriteInt64LittleEndian(slot[SlotFormat.LsnFloorOffset..], state.LsnFloor);
        BinaryPrimitives.WriteInt64LittleEndian(slot[SlotFormat.SequenceFloorOffset..], state.SequenceFloor);
        BinaryPrimitives.WriteInt64LittleEndian(slot[SlotFormat.TotalPagesOffset..], state.TotalPageCount);
        BinaryPrimitives.WriteInt64LittleEndian(slot[SlotFormat.FreePagesOffset..], state.FreePageCount);
        BinaryPrimitives.WriteInt64LittleEndian(slot[SlotFormat.ModifiedOffset..], state.ModifiedAtUtcTicks);
        BinaryPrimitives.WriteInt64LittleEndian(slot[SlotFormat.RedoLsnOffset..], state.RedoLsn);
        BinaryPrimitives.WriteInt64LittleEndian(slot[SlotFormat.RedoPositionOffset..], state.RedoOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(slot[SlotFormat.RedoNumberOffset..], state.RedoNumber);
        identity.CopyTo(slot[SlotFormat.IdentityOffset..]);
        BinaryPrimitives.WriteUInt32LittleEndian(slot[SlotFormat.ChecksumOffset..], SlotFormat.ComputeSlotChecksum(slot));
    }

    /// <summary>
    /// Verifies the checksum, generation, floors and redo fields.
    /// </summary>
    internal static bool TryReadSlot(ReadOnlySpan<byte> page0, int index, out StorageHeaderSlot? state)
    {
        if (!SlotFormat.TryReadSlot(page0, index, out var fields))
        {
            state = null;
            return false;
        }

        state = new StorageHeaderSlot(fields.Generation, fields.LsnFloor, fields.SequenceFloor,
            fields.TotalPageCount, fields.FreePageCount, fields.ModifiedAtUtcTicks, fields.RedoLsn,
            fields.RedoOffset, fields.RedoNumber);
        return true;
    }

    private static uint ComputeIdentityChecksum(ReadOnlySpan<byte> identity)
    {
        var block = identity[..StorageFileHeader.ByteSize];
        uint state = Crc32C.Begin();
        state = Crc32C.Append(state, block[..blockChecksumOffset]);
        state = Crc32C.AppendZeros(state, sizeof(uint));
        state = Crc32C.Append(state, block[(blockChecksumOffset + sizeof(uint))..]);
        return Crc32C.Finalize(state);
    }
}
