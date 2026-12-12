using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal sealed partial class HnswPages
{
    private const int elementFooterSize = 24;
    private const int elementListOffset = bodyBytes - elementFooterSize;
    private const int availableElementsOffset = 40;
    private const int freePagesOffset = 48;
    private const int sideListsOffset = 96;
    // Zero is never a side-page id. Even an external-base element can use this
    // otherwise impossible combination to distinguish vacancy from logical death.
    private const ulong freeElementMarker = tombstoneMask | 1;

    private StoragePageHandle TakePage(StorageTransaction bracket, Span<byte> header)
    {
        long head = (long)ReadUInt64(header, freePagesOffset);
        if (head == 0) { return AllocatePage(bracket); }
        var pin = Write(bracket, head);
        var body = pin.Page.AsBodySpan();
        if (!IsOwnedBy(pin, Registration.OwnerId) || !body[..2].SequenceEqual("HF"u8) || body[2] != Version)
        {
            pin.Dispose();
            throw ReportCorruption(head);
        }
        WriteUInt64(header, freePagesOffset, ReadUInt64(body, 8));
        return pin;
    }

    private static void ReturnPage(Span<byte> header, StoragePageHandle pin)
    {
        var body = pin.Page.AsBodySpan();
        body.Clear();
        "HF"u8.CopyTo(body);
        body[2] = Version;
        WriteUInt64(body, 8, ReadUInt64(header, freePagesOffset));
        WriteUInt64(header, freePagesOffset, (ulong)(long)pin.Id);
        pin.MarkDirty();
    }

    private void LinkAvailableElementPage(StorageTransaction bracket, Span<byte> header, StoragePageHandle pin)
    {
        var body = GetElementBody(pin);
        long head = (long)ReadUInt64(header, availableElementsOffset);
        WriteUInt64(body, elementListOffset, 0);
        WriteUInt64(body, elementListOffset + 8, (ulong)head);
        if (head != 0)
        {
            using var next = Write(bracket, head);
            WriteUInt64(GetElementBody(next), elementListOffset, (ulong)(long)pin.Id);
            next.MarkDirty();
        }
        WriteUInt64(header, availableElementsOffset, (ulong)(long)pin.Id);
    }

    private void UnlinkAvailableElementPage(StorageTransaction bracket, Span<byte> header, StoragePageHandle pin)
    {
        var body = GetElementBody(pin);
        long previous = (long)ReadUInt64(body, elementListOffset);
        long next = (long)ReadUInt64(body, elementListOffset + 8);
        if (previous == 0)
        {
            if (ReadUInt64(header, availableElementsOffset) != (ulong)(long)pin.Id) { throw ReportCorruption((long)pin.Id); }
            WriteUInt64(header, availableElementsOffset, (ulong)next);
        }
        else
        {
            using var neighbor = Write(bracket, previous);
            WriteUInt64(GetElementBody(neighbor), elementListOffset + 8, (ulong)next);
            neighbor.MarkDirty();
        }
        if (next != 0)
        {
            using var neighbor = Write(bracket, next);
            WriteUInt64(GetElementBody(neighbor), elementListOffset, (ulong)previous);
            neighbor.MarkDirty();
        }
        body.Slice(elementListOffset, 16).Clear();
    }

    // The slot is detached from the graph and its reference map. The caller
    // publishes the popped retirement-stack head in this same bracket.
    internal void Reclaim(StorageTransaction bracket, long id)
    {
        using var metadata = Write(bracket, Registration.RootPageId);
        var header = GetMetadataBody(metadata);
        WriteAddress(header, mapEnabledOffset, 1);
        using var pin = Write(bracket, GetPageId(id));
        var record = GetRecord(pin, id);
        var body = GetElementBody(pin);
        var footer = body[^elementFooterSize..];
        bool wasFull = footer[17] == _slots;
        if (footer[17] == 0) { throw ReportCorruption((long)pin.Id); }
        if (footer[17] == 1)
        {
            // Confirm the claimed final occupant against the slot markers before
            // returning this page. A damaged count must never erase a survivor.
            int last = GetSlot(id);
            for (int slot = 0; slot < body[3]; slot++)
            {
                int at = elementHeaderSize + slot * _recordBytes + 24;
                if (slot != last && ReadUInt64(body, at) != freeElementMarker)
                { throw ReportCorruption((long)pin.Id); }
            }
        }
        long side = GetSideAddress(record);
        if (side != 0) { FreeSide(bracket, header, side, id); }
        record.Clear();
        WriteUInt64(record, 24, freeElementMarker);
        record[0] = footer[16];
        footer[16] = checked((byte)(GetSlot(id) + 1));
        footer[17]--;
        if (footer[17] == 0)
        {
            if (!wasFull) { UnlinkAvailableElementPage(bracket, header, pin); }
            ReturnPage(header, pin);
        }
        else if (wasFull) { LinkAvailableElementPage(bracket, header, pin); }
        pin.MarkDirty();
        metadata.MarkDirty();
    }

    internal bool TryReadReceiptState(long id, ulong reference, out ElementState state)
    {
        state = default;
        using var pin = Read(GetPageId(id));
        var body = pin.Page.AsBodySpan();
        if (IsOwnedBy(pin, Registration.OwnerId) && body[2] == Version &&
            (body[..2].SequenceEqual("HF"u8) || body[..2].SequenceEqual("HA"u8))) { return false; }
        int slot = GetSlot(id);
        if (slot >= GetElementBody(pin)[3]) { return false; }
        var record = body.Slice(elementHeaderSize + slot * _recordBytes, _recordBytes);
        if (ReadUInt64(record, 24) == freeElementMarker || ReadUInt64(record, 0) != reference) { return false; }
        state = ReadState(id);
        return true;
    }

    private static int ChangeSideCount(Span<byte> body, int delta)
    {
        int count = BinaryPrimitives.ReadUInt16LittleEndian(body[8..]) + delta;
        BinaryPrimitives.WriteUInt16LittleEndian(body[8..], checked((ushort)count));
        return count;
    }

    private void FreeSide(StorageTransaction bracket, Span<byte> header, long address, long element)
    {
        using var pin = Write(bracket, GetSidePageId(address));
        var item = GetSideRecord(pin, address, element);
        int list = sideListsOffset + sizeof(ulong) * item[4];
        WriteAddress(item, 0, 0);
        long next = (long)ReadUInt64(header, list);
        WriteUInt64(item, 8, 0);
        WriteUInt64(item, 16, (ulong)next);
        if (next != 0) { SetFreeSideLink(bracket, next, 8, address); }
        WriteUInt64(header, list, (ulong)address);
        pin.MarkDirty();
        var body = pin.Page.AsBodySpan();
        if (ChangeSideCount(body, -1) != 0) { return; }

        // At most one page of records is removed from the size-class lists.
        // The empty page can then serve either element storage or any side size.
        var (used, slots) = ReadSideHeader(pin);
        for (int i = 0; i < slots; i++)
        {
            var free = GetSideSlot(pin, i, used, slots);
            long slotAddress = ((long)pin.Id << 10) | (uint)i;
            RemoveFreeSide(bracket, header, slotAddress, free);
        }
        if (ReadUInt64(header, 32) == (ulong)(long)pin.Id) { WriteUInt64(header, 32, 0); }
        ReturnPage(header, pin);
    }

    private void RemoveFreeSide(StorageTransaction bracket, Span<byte> header, long address, Span<byte> item)
    {
        if (ReadUInt32(item, 0) != 0) { throw ReportCorruption(GetSidePageId(address)); }
        int list = sideListsOffset + sizeof(ulong) * item[4];
        long previous = (long)ReadUInt64(item, 8);
        long next = (long)ReadUInt64(item, 16);
        if (previous == 0)
        {
            if (ReadUInt64(header, list) != (ulong)address) { throw ReportCorruption(GetSidePageId(address)); }
            WriteUInt64(header, list, (ulong)next);
        }
        else { SetFreeSideLink(bracket, previous, 16, next); }
        if (next != 0) { SetFreeSideLink(bracket, next, 8, previous); }
    }

    private void SetFreeSideLink(StorageTransaction bracket, long address, int offset, long target)
    {
        using var pin = Write(bracket, GetSidePageId(address));
        var (used, slots) = ReadSideHeader(pin);
        var free = GetSideSlot(pin, GetSideSlotIndex(address), used, slots);
        if (ReadUInt32(free, 0) != 0) { throw ReportCorruption((long)pin.Id); }
        WriteUInt64(free, offset, (ulong)target);
        pin.MarkDirty();
    }
}
