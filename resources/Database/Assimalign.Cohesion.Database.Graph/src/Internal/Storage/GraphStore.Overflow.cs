using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    // All versions share one owner so short tails can share a page. Each chunk
    // belongs to exactly one chain and participates in ordinary stamped undo.
    internal const ulong OverflowOwner = 1UL << 63;
    private const int chunkHeader = 46;
    internal const int ChunkCapacity = SlottedPage.MaxRecordSize - chunkHeader;
    private const int pointerSize = 28;

    // A shorter value gains too little to leave the record by itself.
    internal const int MinimumOverflowValue = 1024;

    // Bounds the pointers of one record. Further large values leave with the property map.
    internal const int MaximumOverflowValues = 64;

    // Names up to this size stay in the record. The longest pointer list still fits beside them.
    internal const int MaximumInlineNames = SlottedPage.MaxRecordSize / 2;

    // A chain lives from the version that wrote it to the last version that names it, so an
    // unchanged part is stored once. The stamps on its chunks bound the same life.
    private readonly record struct OverflowPointer(int Length, ulong Location, ulong Writer, ulong Revision);

    private static bool IsOverflow(ReadOnlySpan<byte> bytes) => (bytes[16] & GraphRecordCodec.OverflowFlag) != 0;

    // Shortens an encoded record to one that fits a page. The largest string and vector values
    // leave first. When the rest is still too long, the names leave if they take more than half
    // a record, and last the property map as a whole. Each part that leaves is one chain, and a
    // part the prior version already keeps in a chain leaves without being written again.
    private byte[] Spill(StorageTransaction bracket, ReadOnlySpan<byte> record, Reference? prior, TransactionContext context)
    {
        OverflowPointer[] known = [];
        if (prior is { } reference)
        {
            var replaced = _storage.ReadEntry(reference.PageId, reference.SlotIndex);
            if (IsOverflow(replaced.Span)) { known = ReadPointers(replaced.Span, reference.PageId, reference.SlotIndex); }
        }
        int names = GraphRecordCodec.NamesStart(record), map = GraphRecordCodec.SkipNames(record);
        int size = record.Length + 1, count = 0;
        var values = LargeValues(record, map);
        var moved = new OverflowPointer?[values.Count];
        int[] largest = [.. Enumerable.Range(0, values.Count).OrderByDescending(i => values[i].Length).Take(MaximumOverflowValues)];
        foreach (int i in largest)
        {
            if (TakeChain(known, record, Value(record, values[i])) is { } pointer) { Move(i, pointer); }
        }
        foreach (int i in largest)
        {
            if (size <= SlottedPage.MaxRecordSize) { break; }
            if (moved[i] is null) { Move(i, WriteChain(bracket, record, Value(record, values[i]), context)); }
        }

        // Values keep the first indexes, so a stored property map does not depend on the names.
        OverflowPointer? namesPointer = null, mapPointer = null;
        if (size > SlottedPage.MaxRecordSize && map - names > MaximumInlineNames)
        {
            namesPointer = TakeChain(known, record, record[names..map]) ?? WriteChain(bracket, record, record[names..map], context);
            size += 4 + pointerSize - (map - names);
        }
        if (size > SlottedPage.MaxRecordSize)
        {
            var rest = new ArrayBufferWriter<byte>(record.Length - map);
            WriteMap(rest, record, map, values, moved);
            mapPointer = TakeChain(known, record, rest.WrittenSpan) ?? WriteChain(bracket, record, rest.WrittenSpan, context);
        }

        // Compose the root. A marker with the chain's index stands where each part was.
        var root = new ArrayBufferWriter<byte>(SlottedPage.MaxRecordSize);
        root.Write(record[..names]);
        if (namesPointer is null) { root.Write(record[names..map]); }
        else if (GraphRecordCodec.Kind(record) == 2) { root.Write<byte>([0, (byte)count]); }
        else { WriteInt32(root, ~count); }
        if (mapPointer is null) { WriteMap(root, record, map, values, moved); }
        else { WriteInt32(root, namesPointer is null ? ~count : ~(count + 1)); }
        foreach (var pointer in moved) { WritePointer(root, pointer); }
        WritePointer(root, namesPointer);
        WritePointer(root, mapPointer);
        root.Write<byte>([(byte)(count + (namesPointer is null ? 0 : 1) + (mapPointer is null ? 0 : 1))]);
        byte[] bytes = root.WrittenSpan.ToArray();
        bytes[16] |= GraphRecordCodec.OverflowFlag;
        return bytes;

        void Move(int index, OverflowPointer pointer)
        {
            moved[index] = pointer;
            size += 2 + pointerSize - values[index].Length;
            count++;
        }

        static ReadOnlySpan<byte> Value(ReadOnlySpan<byte> record, (int Start, int Length) value) => record.Slice(value.Start, value.Length);
    }

    private static List<(int Start, int Length)> LargeValues(ReadOnlySpan<byte> record, int map)
    {
        var values = new List<(int, int)>();
        int offset = map + 4;
        for (int i = BinaryPrimitives.ReadInt32LittleEndian(record[map..]); i > 0; i--)
        {
            int start = GraphRecordCodec.SkipString(record, offset);
            offset = GraphRecordCodec.SkipValue(record, start);
            if (offset - start >= MinimumOverflowValue) { values.Add((start, offset - start)); }
        }
        return values;
    }

    // Copies a property map with an index in the place of each value that has its own chain.
    private static void WriteMap(ArrayBufferWriter<byte> output, ReadOnlySpan<byte> record, int map,
        List<(int Start, int Length)> values, OverflowPointer?[] moved)
    {
        int copied = map;
        byte index = 0;
        for (int i = 0; i < moved.Length; i++)
        {
            if (moved[i] is null) { continue; }
            output.Write(record[copied..values[i].Start]);
            output.Write<byte>([GraphRecordCodec.OverflowValueTag, index++]);
            copied = values[i].Start + values[i].Length;
        }
        output.Write(record[copied..]);
    }

    private static void WritePointer(ArrayBufferWriter<byte> output, OverflowPointer? value)
    {
        if (value is not { } pointer) { return; }
        var target = output.GetSpan(pointerSize);
        BinaryPrimitives.WriteInt32LittleEndian(target, pointer.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(target[4..], pointer.Location);
        BinaryPrimitives.WriteUInt64LittleEndian(target[12..], pointer.Writer);
        BinaryPrimitives.WriteUInt64LittleEndian(target[20..], pointer.Revision);
        output.Advance(pointerSize);
    }

    private static void WriteInt32(ArrayBufferWriter<byte> output, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(output.GetSpan(4), value);
        output.Advance(4);
    }

    // The pointers end the root, so they are found without parsing its body.
    private static OverflowPointer[] ReadPointers(ReadOnlySpan<byte> root, PageId page, int slot)
    {
        int count = root[^1];
        int start = root.Length - 1 - count * pointerSize;
        if (count is 0 or > MaximumOverflowValues + 2 || start < GraphRecordCodec.NamesStart(root))
        { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
        var pointers = new OverflowPointer[count];
        for (int i = 0; i < count; i++)
        {
            var bytes = root[(start + i * pointerSize)..];
            pointers[i] = new OverflowPointer(BinaryPrimitives.ReadInt32LittleEndian(bytes),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[4..]), BinaryPrimitives.ReadUInt64LittleEndian(bytes[12..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[20..]));
            if (pointers[i].Length is <= 0 or > GraphRecordCodec.MaxLogicalSize)
            { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
        }
        return pointers;
    }

    // Finds the prior version's chain with the same bytes and takes it out of the list: two
    // equal values keep two chains, because each pointer frees its own.
    private OverflowPointer? TakeChain(OverflowPointer[] known, ReadOnlySpan<byte> record, ReadOnlySpan<byte> content)
    {
        for (int i = 0; i < known.Length; i++)
        {
            var pointer = known[i];
            if (pointer.Length != content.Length || !ChainEquals(record, pointer, content)) { continue; }
            known[i] = default;
            return pointer;
        }
        return null;
    }

    private bool ChainEquals(ReadOnlySpan<byte> record, OverflowPointer pointer, ReadOnlySpan<byte> content)
    {
        var (page, slot) = GraphStorage.UnpackLocation(pointer.Location);
        ulong next = pointer.Location;
        for (int offset = 0; offset < pointer.Length; offset += ChunkCapacity)
        {
            var chunk = ReadChunk(record, pointer, offset, ref page, ref slot, ref next).Span[chunkHeader..];
            if (!chunk.SequenceEqual(content.Slice(offset, chunk.Length))) { return false; }
        }
        return true;
    }

    // Built tail first. The caller creates the root last, so reverse logical undo removes it first.
    private OverflowPointer WriteChain(StorageTransaction bracket, ReadOnlySpan<byte> record, ReadOnlySpan<byte> content, TransactionContext context)
    {
        var buffer = new byte[SlottedPage.MaxRecordSize];
        record[..34].CopyTo(buffer);
        ulong next = 0;
        for (int offset = (content.Length - 1) / ChunkCapacity * ChunkCapacity; offset >= 0; offset -= ChunkCapacity)
        {
            int size = Math.Min(ChunkCapacity, content.Length - offset);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(34), content.Length - offset);
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(38), next);
            content.Slice(offset, size).CopyTo(buffer.AsSpan(chunkHeader));
            var chunk = _storage.InsertOwned(bracket, OverflowOwner, buffer.AsSpan(0, chunkHeader + size));
            _coordinator.VersionStore.RecordCreated(context.Sequence, chunk.PageId, chunk.SlotIndex);
            next = GraphStorage.PackLocation(chunk.PageId, chunk.SlotIndex);
        }
        return new OverflowPointer(content.Length, next, context.Sequence.Value, BinaryPrimitives.ReadUInt64LittleEndian(record[26..]));
    }

    // Stamps the chains of a version that ends. An update keeps those its new version names.
    private void TombstoneChains(StorageTransaction bracket, ReadOnlySpan<byte> root, Reference reference, ulong successor, TransactionContext context)
    {
        OverflowPointer[] kept = [];
        if (successor != 0)
        {
            var (page, slot) = GraphStorage.UnpackLocation(successor);
            var bytes = _storage.ReadEntry(page, slot);
            if (IsOverflow(bytes.Span)) { kept = ReadPointers(bytes.Span, page, slot); }
        }
        foreach (var pointer in ReadPointers(root, reference.PageId, reference.SlotIndex))
        {
            if (Array.IndexOf(kept, pointer) >= 0) { continue; }
            var (page, slot) = (reference.PageId, reference.SlotIndex);
            ulong next = pointer.Location;
            for (int offset = 0; offset < pointer.Length; offset += ChunkCapacity)
            {
                var chunk = ReadChunk(root, pointer, offset, ref page, ref slot, ref next);
                _storage.UpdateEntry(bracket, page, slot, RecordVersionStamp.WithDeleter(chunk.Span, context.Sequence));
                _coordinator.VersionStore.RecordTombstoned(context.Sequence, page, slot);
            }
        }
    }

    // Visibility was decided at the root. A concurrent deleter can change each stamp
    // independently, but the reader's snapshot pins the immutable bytes. An empty link reports
    // the record that holds it, and a missing or damaged chunk its own place.
    private ReadOnlyMemory<byte> ReadChunk(ReadOnlySpan<byte> owner, OverflowPointer pointer, int offset,
        ref PageId page, ref int slot, ref ulong next)
    {
        if (next >> 16 == 0) { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
        (page, slot) = GraphStorage.UnpackLocation(next);
        int remaining = pointer.Length - offset;
        int size = Math.Min(remaining, ChunkCapacity);
        if (!_storage.TryReadRecord(page, slot, OverflowOwner, out var chunk) || chunk.Length != chunkHeader + size ||
            chunk.Span[16] != GraphRecordCodec.Kind(owner) || chunk.Span[17] != GraphRecordCodec.FormatVersion ||
            !chunk.Span[18..26].SequenceEqual(owner[18..26]) ||
            BinaryPrimitives.ReadUInt64LittleEndian(chunk.Span) != pointer.Writer ||
            BinaryPrimitives.ReadUInt64LittleEndian(chunk.Span[26..]) != pointer.Revision ||
            BinaryPrimitives.ReadInt32LittleEndian(chunk.Span[34..]) != remaining)
        { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
        next = BinaryPrimitives.ReadUInt64LittleEndian(chunk.Span[38..]);
        if ((next == 0) != (remaining == size))
        { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
        return chunk;
    }

    // Puts the chains back in their places. A caller that names one property gets the labels or
    // type and at most that property, and the chains of the other values are not read. No stored
    // property has an empty name, so an empty name leaves the properties out.
    private ReadOnlyMemory<byte> Expand(ReadOnlyMemory<byte> bytes, PageId page, int slot, string? property = null)
    {
        if (!IsOverflow(bytes.Span)) { return bytes; }
        var root = bytes.Span;
        try
        {
            var pointers = ReadPointers(root, page, slot);
            int end = root.Length - 1 - pointers.Length * pointerSize;
            long capacity = end;
            if (property is null) { foreach (var pointer in pointers) { capacity += pointer.Length; } }
            if (GraphRecordCodec.Kind(root) is not (1 or 2) || capacity > GraphRecordCodec.MaxLogicalSize + SlottedPage.MaxRecordSize)
            { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
            int names = GraphRecordCodec.NamesStart(root), map = GraphRecordCodec.SkipNames(root);
            int labels = BinaryPrimitives.ReadInt32LittleEndian(root[names..]);
            int? namesIndex = GraphRecordCodec.Kind(root) == 1 ? labels < 0 ? ~labels : null : root[names] == 0 ? root[map++] : null;
            var properties = root[map..end];
            int entries = BinaryPrimitives.ReadInt32LittleEndian(properties);
            int? mapIndex = entries < 0 ? ~entries : null;

            // Each chain is named exactly once: the values in map order, then the names, then the map.
            int values = pointers.Length - (namesIndex is null ? 0 : 1) - (mapIndex is null ? 0 : 1);
            if (namesIndex is { } index && index != values ||
                mapIndex is { } last && (last != pointers.Length - 1 || properties.Length != 4))
            { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }

            var output = new ArrayBufferWriter<byte>((int)capacity);
            output.Write(root[..16]);
            output.Write<byte>([GraphRecordCodec.Kind(root)]);
            output.Write(root[17..names]);
            if (namesIndex is null) { output.Write(root[names..map]); }
            else { AppendChain(output, root, pointers[values], page, slot); }
            if (property is { Length: 0 })
            {
                WriteInt32(output, 0);
                return output.WrittenMemory;
            }
            if (mapIndex is not null)
            {
                var stored = new ArrayBufferWriter<byte>(pointers[^1].Length);
                AppendChain(stored, root, pointers[^1], page, slot);
                properties = stored.WrittenSpan;
            }
            AppendMap(output, properties, root, pointers.AsSpan(0, values), page, slot, property);
            return output.WrittenMemory;
        }
        catch (Exception error) when (error is ArgumentOutOfRangeException or IndexOutOfRangeException)
        { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid, error); }
    }

    // Walks the whole map also for one property, so a value without its chain never goes unnoticed.
    private void AppendMap(ArrayBufferWriter<byte> output, ReadOnlySpan<byte> properties, ReadOnlySpan<byte> root,
        ReadOnlySpan<OverflowPointer> pointers, PageId page, int slot, string? property)
    {
        ReadOnlySpan<byte> name = property is null ? default : GraphRecordCodec.PropertyName(property);
        int offset = 4, copied = 0, next = 0, found = -1;
        OverflowPointer? chain = null;
        for (int i = BinaryPrimitives.ReadInt32LittleEndian(properties); i != 0; i--)
        {
            int key = offset, value = GraphRecordCodec.SkipString(properties, key);
            offset = GraphRecordCodec.SkipValue(properties, value);
            bool chained = properties[value] == GraphRecordCodec.OverflowValueTag;
            if (chained && properties[value + 1] != next++) { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
            if (property is null)
            {
                if (!chained) { continue; }
                output.Write(properties[copied..value]);
                AppendChain(output, root, pointers[next - 1], page, slot);
                copied = offset;
            }
            else if (properties[key..value].SequenceEqual(name))
            {
                (found, copied) = (value, offset);
                if (chained) { chain = pointers[next - 1]; }
            }
        }
        if (offset != properties.Length || next != pointers.Length)
        { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
        if (property is null)
        {
            output.Write(properties[copied..]);
            return;
        }
        WriteInt32(output, found < 0 ? 0 : 1);
        if (found < 0) { return; }
        output.Write(name);
        if (chain is { } pointer) { AppendChain(output, root, pointer, page, slot); }
        else { output.Write(properties[found..copied]); }
    }

    private void AppendChain(ArrayBufferWriter<byte> output, ReadOnlySpan<byte> root, OverflowPointer pointer, PageId page, int slot)
    {
        ulong next = pointer.Location;
        for (int offset = 0; offset < pointer.Length; offset += ChunkCapacity)
        { output.Write(ReadChunk(root, pointer, offset, ref page, ref slot, ref next).Span[chunkHeader..]); }
    }
}
