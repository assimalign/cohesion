using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal sealed partial class HnswPages
{
    private const int sidePageHeader = 16;
    private const int sideRecordHeader = 24;

    // Side records never grow or move. The definition fixes the base capacity,
    // insertion fixes the level, and every record reserves its incarnation fields.
    // A side page holds at most 310 records of the smallest size including their
    // directory entries. A ten-bit slot and page id address any record directly.
    private static long GetSidePageId(long address) => address >> 10;
    private static int GetSideSlotIndex(long address) => (int)(address & 1023);
    private static long GetSideAddress(ReadOnlySpan<byte> record) => (long)(ReadUInt64(record, 24) & ~tombstoneMask);

    private int GetSideRecordSize(int level)
    {
        int bytes = sideRecordHeader + (level + (_externalBase ? 2 : 0)) * M * sizeof(uint);
        return (bytes + 7) & ~7;
    }

    private long AllocateAuxiliary(StorageTransaction bracket, long node, int level, long previousVersion)
    {
        using var metadata = Write(bracket, Registration.RootPageId);
        var header = GetMetadataBody(metadata);
        int list = sideListsOffset + sizeof(ulong) * level;
        long reusable = (long)ReadUInt64(header, list);
        if (reusable != 0)
        {
            using var freed = Write(bracket, GetSidePageId(reusable));
            var (extent, entries) = ReadSideHeader(freed);
            var item = GetSideSlot(freed, GetSideSlotIndex(reusable), extent, entries);
            if (ReadUInt32(item, 0) != 0 || item[4] != level) { throw ReportCorruption((long)freed.Id); }
            RemoveFreeSide(bracket, header, reusable, item);
            item.Clear();
            WriteAddress(item, 0, node);
            item[4] = (byte)level;
            WriteAddress(item, 8, previousVersion);
            ChangeSideCount(freed.Page.AsBodySpan(), 1);
            freed.MarkDirty();
            metadata.MarkDirty();
            return reusable;
        }
        long last = BinaryPrimitives.ReadInt64LittleEndian(header[32..]);
        int size = GetSideRecordSize(level);
        int used = sidePageHeader;
        int slots = 0;
        if (last != 0)
        {
            using var pin = Read(last);
            (used, slots) = ReadSideHeader(pin);
            // The last slot must end at the advertised append position before a
            // writer can use that position. A shortened used count must not make
            // live neighbor bytes look like space for another record.
            GetSideSlot(pin, slots - 1, used, slots);
        }

        bool allocate = last == 0 || size > bodyBytes - used - sizeof(ushort) * (slots + 1);
        using var writable = allocate ? TakePage(bracket, header) : Write(bracket, last);
        long page = (long)writable.Id;
        if (page > long.MaxValue >> 10) { throw new IndexException(ErrorMessages.HnswAddressLimit); }
        var body = writable.Page.AsBodySpan();
        if (allocate)
        {
            used = sidePageHeader;
            slots = 0;
            body.Clear();
            "HA"u8.CopyTo(body);
            body[2] = Version;
        }
        var record = body.Slice(used, size);
        WriteAddress(record, 0, node);
        record[4] = checked((byte)level);
        WriteAddress(record, 8, previousVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(body[4..], (ushort)(used + size));
        BinaryPrimitives.WriteUInt16LittleEndian(body[6..], (ushort)(slots + 1));
        BinaryPrimitives.WriteUInt16LittleEndian(body[(bodyBytes - sizeof(ushort) * (slots + 1))..], (ushort)used);
        ChangeSideCount(body, 1);
        writable.MarkDirty();
        if (allocate)
        {
            BinaryPrimitives.WriteInt64LittleEndian(header[32..], page);
            metadata.MarkDirty();
        }
        return (page << 10) | (uint)slots;
    }

    private (int Used, int Slots) ReadSideHeader(StoragePageHandle pin)
    {
        var body = pin.Page.AsBodySpan();
        if (!IsOwnedBy(pin, Registration.OwnerId) || body.Length != bodyBytes || !body[..2].SequenceEqual("HA"u8))
        { throw ReportCorruption((long)pin.Id); }
        int used = BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
        int slots = BinaryPrimitives.ReadUInt16LittleEndian(body[6..]);
        if (body[2] != Version || slots == 0 || BinaryPrimitives.ReadUInt16LittleEndian(body[8..]) > slots || (used & 7) != 0 ||
            used < sidePageHeader + sideRecordHeader * slots || used > bodyBytes - sizeof(ushort) * slots)
        { throw ReportCorruption((long)pin.Id, body[2]); }
        return (used, slots);
    }

    private Span<byte> GetSideRecord(StoragePageHandle pin, long address, long node)
    {
        var (used, slots) = ReadSideHeader(pin);
        var record = GetSideSlot(pin, GetSideSlotIndex(address), used, slots);
        if (ReadUInt32(record, 0) != node) { throw ReportCorruption((long)pin.Id); }
        return record;
    }

    private Span<byte> GetSideSlot(StoragePageHandle pin, int slot, int used, int slots)
    {
        var body = pin.Page.AsBodySpan();
        if (slot >= slots) { throw ReportCorruption((long)pin.Id); }
        int directoryOffset = bodyBytes - sizeof(ushort) * (slot + 1);
        int start = BinaryPrimitives.ReadUInt16LittleEndian(body[directoryOffset..]);
        int end = slot + 1 == slots ? used : BinaryPrimitives.ReadUInt16LittleEndian(body[(directoryOffset - 2)..]);
        if (start < sidePageHeader || (start & 7) != 0 || end > used || start > end - sideRecordHeader)
        { throw ReportCorruption((long)pin.Id); }
        var record = body[start..end];
        if (record[4] > MaximumLevel || GetSideRecordSize(record[4]) != record.Length)
        { throw ReportCorruption((long)pin.Id); }
        return record;
    }

    private Span<byte> GetSideLinks(StoragePageHandle pin, long address, long node, int level)
    {
        var record = GetSideRecord(pin, address, node);
        if (level < 0 || level > record[4] || (level == 0 && !_externalBase))
        { throw ReportCorruption((long)pin.Id); }
        int width = sizeof(uint) * M;
        if (level == 0) { return record.Slice(sideRecordHeader, 2 * width); }
        int start = sideRecordHeader + ((_externalBase ? 2 : 0) + level - 1) * width;
        return record.Slice(start, width);
    }
}
