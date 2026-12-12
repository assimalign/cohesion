using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal sealed partial class HnswPages
{
    // The same page lookup serves every HNSW edge without a dictionary probe.
    // The dictionary is used only to resolve the model's opaque reference.
    private long GetPageId(long id) => 1 + (id - 1) / _slots;
    private int GetSlot(long id) => (int)((id - 1) % _slots);

    private Span<byte> GetElementBody(StoragePageHandle pin)
    {
        var body = pin.Page.AsBodySpan();
        if (!IsOwnedBy(pin, Registration.OwnerId) || body.Length != bodyBytes || !body[..2].SequenceEqual("HE"u8))
        { throw ReportCorruption((long)pin.Id); }
        if (body[2] != Version || body[3] > _slots) { throw ReportCorruption((long)pin.Id, body[2]); }
        return body;
    }

    private Span<byte> GetRecord(StoragePageHandle pin, long id)
    {
        var body = GetElementBody(pin);
        int slot = GetSlot(id);
        if (id <= 0 || slot >= body[3]) { throw ReportCorruption((long)pin.Id); }
        var record = body.Slice(elementHeaderSize + slot * _recordBytes, _recordBytes);
        if (ReadUInt64(record, 24) == freeElementMarker || (_externalBase && GetSideAddress(record) == 0)) { throw ReportCorruption((long)pin.Id); }
        return record;
    }

    internal long Allocate(StorageTransaction bracket, ulong reference, ulong writer, DatabaseVector vector,
        int level, long previousVersion)
    {
        using var metadata = Write(bracket, Registration.RootPageId);
        var header = GetMetadataBody(metadata);
        long tail = ReadUInt32(header, 28);
        long first = (long)ReadUInt64(header, availableElementsOffset);
        using var pin = first == 0 ? TakePage(bracket, header) : Write(bracket, first);
        long page = (long)pin.Id;
        var body = pin.Page.AsBodySpan();
        if (first == 0)
        {
            body.Clear();
            "HE"u8.CopyTo(body);
            body[2] = Version;
            LinkAvailableElementPage(bracket, header, pin);
        }
        else { GetElementBody(pin); }

        var footer = body[^elementFooterSize..];
        int slot;
        if (footer[16] == 0)
        {
            slot = body[3];
            if (slot >= _slots) { throw ReportCorruption(page); }
            body[3]++;
        }
        else
        {
            slot = footer[16] - 1;
            if (slot >= body[3]) { throw ReportCorruption(page); }
            var free = body.Slice(elementHeaderSize + slot * _recordBytes, _recordBytes);
            if (ReadUInt64(free, 24) != freeElementMarker) { throw ReportCorruption(page); }
            footer[16] = free[0];
        }
        footer[17]++;
        if (footer[17] == _slots)
        { UnlinkAvailableElementPage(bracket, header, pin); }

        if (page - 1 > (uint.MaxValue - slot - 1) / _slots) { throw new IndexException(ErrorMessages.HnswAddressLimit); }
        long id = 1 + (page - 1) * _slots + slot;
        InvalidateScanSlot(id);
        var record = body.Slice(elementHeaderSize + slot * _recordBytes, _recordBytes);
        record.Clear();
        WriteUInt64(record, 0, reference);
        WriteUInt64(record, 8, writer);
        if (_externalBase || level != 0 || previousVersion != 0)
        {
            WriteUInt64(record, 24, (ulong)AllocateAuxiliary(bracket, id, level, previousVersion));
        }
        WriteAddress(record, olderOffset, tail);
        var coordinates = record.Slice(_coordinatesOffset, Dimension * sizeof(float));
        if (BitConverter.IsLittleEndian) { MemoryMarshal.AsBytes(vector.Components).CopyTo(coordinates); }
        else
        {
            for (int i = 0; i < Dimension; i++)
            { BinaryPrimitives.WriteSingleLittleEndian(coordinates[(i * sizeof(float))..], vector.Components[i]); }
        }
        pin.MarkDirty();

        // Publish only complete targets. A late failure can leave an uncommitted
        // bridge, but every pointer still names an initialized slot. Rollback
        // restores the chain, upper arcs, mappings and metadata under this latch.
        if (tail != 0)
        {
            using var previous = Write(bracket, GetPageId(tail));
            WriteAddress(GetRecord(previous, tail), olderOffset + 4, id);
            previous.MarkDirty();
        }
        WriteAddress(header, 28, id);
        metadata.MarkDirty();
        return id;
    }

    internal readonly record struct ElementState(ulong Reference, ulong Writer, ulong Deleter, bool Tombstone,
        long PreviousVersion, ulong DeleteOrdinal, long Older, long Newer);

    // Validate the forward edge while walking backwards. At a fork or the first
    // repeated vertex of a cycle, one vertex would need two different successors.
    // The tail's expected successor is zero.
    internal ElementState WalkBack(long id, long newer)
    {
        var state = ReadState(id);
        if (state.Newer != newer) { throw ReportCorruption(GetPageId(id)); }
        return state;
    }

    internal ElementState ReadState(long id)
    {
        using var pin = Read(GetPageId(id));
        var record = GetRecord(pin, id);
        ulong flags = ReadUInt64(record, 24);
        long aux = (long)(flags & ~tombstoneMask);
        long previous = 0;
        ulong deleter = ReadUInt64(record, 16);
        // A stamped base-only first incarnation implicitly carries ordinal one.
        // If undo clears that stamp the explicit floor must survive the clear.
        ulong ordinal = deleter == 0 ? 0UL : 1UL;
        if (aux != 0)
        {
            using var extra = Read(GetSidePageId(aux));
            var side = GetSideRecord(extra, aux, id);
            previous = ReadUInt32(side, 8);
            ordinal = ReadUInt64(side, 16);
        }
        long older = ReadUInt32(record, olderOffset);
        long newer = ReadUInt32(record, olderOffset + 4);
        if (older == id || newer == id || previous == id || (older != 0 && older == newer))
        { throw ReportCorruption((long)pin.Id); }
        return new(ReadUInt64(record, 0), ReadUInt64(record, 8), deleter, (flags & tombstoneMask) != 0,
            previous, ordinal, older, newer);
    }

    // The crash fixture steals the durable ordinal at the boundary before writing the
    // element's deleter. It receives a page whose write handle has already closed.
    internal Action<long>? AfterDeleteOrdinalWriteForTest { get; set; }
    internal Action? BetweenSearchLayersForTest { get; set; }
    internal Action? AfterLinkStepForTest { get; set; }

    internal void SetStamps(StorageTransaction bracket, long id, ulong writer, ulong deleter, bool tombstone, ulong deleteOrdinal)
    {
        using var pin = Write(bracket, GetPageId(id));
        var record = GetRecord(pin, id);
        long aux = GetSideAddress(record);
        if (aux == 0 && deleteOrdinal != 0 && (deleteOrdinal != 1 || deleter == 0))
        { aux = AllocateAuxiliary(bracket, id, 0, 0); }
        if (aux != 0)
        {
            using var extra = Write(bracket, GetSidePageId(aux));
            var side = GetSideRecord(extra, aux, id);
            WriteUInt64(side, 16, deleteOrdinal);
            extra.MarkDirty();
        }
        if (aux != 0 && deleter != 0) { AfterDeleteOrdinalWriteForTest?.Invoke(GetSidePageId(aux)); }
        WriteUInt64(record, 8, writer);
        WriteUInt64(record, 16, deleter);
        WriteUInt64(record, 24, (ulong)aux | (tombstone ? tombstoneMask : 0));
        pin.MarkDirty();
    }

    internal int ReadNeighbors(long page, int level, Span<long> output, bool includeChain = true)
    {
        using var pin = Read(GetPageId(page));
        var record = GetRecord(pin, page);
        int count = level == 0 && includeChain ? CopyIds(record[olderOffset..inlineBaseOffset], output, page) : 0;
        if (level == 0 && !_externalBase)
        {
            return count + CopyIds(record[inlineBaseOffset.._coordinatesOffset], output[count..], page);
        }
        long aux = GetSideAddress(record);
        if (aux == 0) { throw ReportCorruption((long)pin.Id); }
        using var extra = Read(GetSidePageId(aux));
        return count + CopyIds(GetSideLinks(extra, aux, page, level), output[count..], page);
    }

    private int CopyIds(ReadOnlySpan<byte> links, Span<long> output, long source)
    {
        int count = 0;
        for (int at = 0; at < links.Length; at += sizeof(uint))
        {
            long id = ReadUInt32(links, at);
            if (id == source) { throw ReportCorruption(GetPageId(id)); }
            if (id != 0) { output[count++] = id; }
        }
        return count;
    }

    internal void SetNeighbors(StorageTransaction bracket, long page, int level, ReadOnlySpan<long> ids)
    {
        if (level == 0 && !_externalBase)
        {
            using var pin = Write(bracket, GetPageId(page));
            StoreIds(GetRecord(pin, page)[inlineBaseOffset.._coordinatesOffset], ids);
            pin.MarkDirty();
        }
        else
        {
            using var pin = Read(GetPageId(page));
            long aux = GetSideAddress(GetRecord(pin, page));
            if (aux == 0) { throw ReportCorruption((long)pin.Id); }
            using var extra = Write(bracket, GetSidePageId(aux));
            StoreIds(GetSideLinks(extra, aux, page, level), ids);
            extra.MarkDirty();
        }
    }

    private static void StoreIds(Span<byte> links, ReadOnlySpan<long> ids)
    {
        int used = ids.Length * sizeof(uint);
        links[used..].Clear();
        for (int i = 0; i < ids.Length; i++) { WriteAddress(links, i * sizeof(uint), ids[i]); }
    }

    internal ulong CopyVector(long element, Span<float> destination, out double squaredNorm)
    {
        using var pin = Read(GetPageId(element));
        var record = GetRecord(pin, element);
        var bytes = record.Slice(_coordinatesOffset, Dimension * sizeof(float));
        var row = destination[..Dimension];
        if (BitConverter.IsLittleEndian) { MemoryMarshal.Cast<byte, float>(bytes).CopyTo(row); }
        else { Decode(bytes, row); }
        // A squared norm is finite exactly when every stored binary32 component is
        // finite. Even Dimension copies of float.MaxValue squared fit in binary64.
        squaredNorm = Metric == VectorMetric.Cosine ? VectorDistance.SquaredNorm(row) : -1;
        bool finite = Metric == VectorMetric.Cosine ? double.IsFinite(squaredNorm) : AllFinite(row);
        if (!finite) { throw ReportCorruption((long)pin.Id); }
        return ReadUInt64(record, 0);
    }

    private static bool AllFinite(ReadOnlySpan<float> values)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i <= values.Length - Vector256<float>.Count; i += Vector256<float>.Count)
            {
                var group = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(values), (nuint)i);
                if (!Vector256.IsFinite(group).AsInt32().Equals(Vector256<int>.AllBitsSet)) { return false; }
            }
        }
        for (; i < values.Length; i++) { if (!float.IsFinite(values[i])) { return false; } }
        return true;
    }

    internal double Measure(long page, DatabaseVector query, double querySquaredNorm, out ulong reference,
        out ulong writer, out ulong deleter, out bool tombstone)
    {
        using var pin = Read(GetPageId(page));
        var record = GetRecord(pin, page);
        reference = ReadUInt64(record, 0);
        writer = ReadUInt64(record, 8);
        deleter = ReadUInt64(record, 16);
        tombstone = (ReadUInt64(record, 24) & tombstoneMask) != 0;
        var coordinates = record.Slice(_coordinatesOffset, Dimension * sizeof(float));
        if (BitConverter.IsLittleEndian)
        { return MeasureComponents(query.Components, MemoryMarshal.Cast<byte, float>(coordinates), (long)pin.Id, querySquaredNorm); }
        Span<float> decoded = stackalloc float[Dimension];
        Decode(coordinates, decoded);
        return MeasureComponents(query.Components, decoded, (long)pin.Id, querySquaredNorm);
    }

    private double MeasureComponents(ReadOnlySpan<float> left, ReadOnlySpan<float> right, long page, double leftSquaredNorm)
    {
        double distance = VectorDistance.Measure(Metric, left, right, leftSquaredNorm);
        if (!double.IsFinite(distance))
        {
            // The one legal nonfinite result is a cosine distance to a zero vector.
            if (Metric != VectorMetric.Cosine || distance != double.PositiveInfinity) { throw ReportCorruption(page); }
            if (!AllFinite(left) || !AllFinite(right)) { throw ReportCorruption(page); }
        }
        return distance;
    }

    private static void Decode(ReadOnlySpan<byte> bytes, Span<float> output)
    {
        for (int i = 0; i < output.Length; i++)
        { output[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * sizeof(float))..]); }
    }
}
