using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlByteOrder
{
    private const int shareAt = 112;
    // The third word lets recovery find the one decoded value for this segment.
    private const int segmentHeader = 16;
    // Stands in the slot of a segment that a second slot finds by the identity of a value.
    private static readonly object _kept = new();

    private readonly record struct Part(int Start, int Length, int Hash, int Offset, int Column);

    // A segment is found by its bytes. Once a second row brings the same bytes, a second slot
    // finds it by the object that brought them, so that later rows skip the encoding.
    private struct Slot
    {
        internal object? Value;
        internal int Hash;
        internal int Location; // offset + 1, zero is free, negative while rebuilding
    }

    [System.Diagnostics.DebuggerDisplay("Long key columns: {Entries}")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(Segments.DebugView))]
    private sealed class Segments
    {
        internal readonly Part[] Parts;
        internal Slot[] Table;
        internal int Entries;
        internal int Count;
        internal int New;
        internal bool Full;
        internal int? TestHash;
        internal long Limit;
        internal long ReferenceBytes;
        internal int Hits;

        internal Segments(int columns, long limit)
        {
            Parts = new Part[columns];
            Table = new Slot[16];
            Limit = limit;
        }

        internal static long Bytes(int columns, int capacity) => 80L + 48 + ((20L * columns + 7) & ~7L) + 16L * capacity;

        private sealed class DebugView
        {
            public DebugView(Segments segments) { _ = segments; }
        }
    }

    private int Get(int offset) => BinaryPrimitives.ReadInt32LittleEndian(Stored(offset));
    private void Set(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(Stored(offset), value);

    private void StartKey()
    {
        if (Sharing is { } segments) { segments.Count = segments.New = 0; }
        if (!_spilling && _garbage > _stored / 2) { Compact(); }
    }

    private Segments CreateSegments(long budget)
    {
        int count = Types?.Length ?? _columns!.Count;
        Reserve(Segments.Bytes(count, 16));
        var segments = new Segments(count, budget / 16);
        _backing = segments;
        return segments;
    }

    private static int Mix(int hash, int column) => unchecked((hash + 7919 * column) * -1640531527);

    private static int Identity(Segments segments, int column, object value)
        => Mix(segments.TestHash ?? RuntimeHelpers.GetHashCode(value), column);

    private static int Content(Segments segments, int column, ReadOnlySpan<byte> bytes)
    {
        if (segments.TestHash is { } forced) { return Mix(forced, column); }
        var hash = new HashCode();
        hash.AddBytes(bytes);
        return Mix(hash.ToHashCode(), column);
    }

    private static bool IsReference(in Slot slot) => slot.Value is not null && !ReferenceEquals(slot.Value, _kept);

    private bool EncodeColumn(int column, DatabaseType type, object? value, SqlBoundOrdering order, long budget)
    {
        int start = _length;
        if (value is not null && type is DatabaseType.String or DatabaseType.Json or DatabaseType.Character
            or DatabaseType.Binary or DatabaseType.JsonBinary or DatabaseType.Array
            && Sharing is { ReferenceBytes: > 0 } segments
            && Reuse(segments, column, value)) { return true; }
        if (!Component(column, type, value, order, element: false)) { return false; }
        if (_length - start >= shareAt && !_spilling)
        {
            // On a very small grant there may be room for only the original
            // object. Decoding even one copy beside it would break admission.
            if (_owner is SqlRowCollector && !ReadsOutput && budget > 0 &&
                SqlHashJoinTable.ValueBytes(value) > budget / 2) { return false; }
            Share(column, value!, start, budget);
        }
        return true;
    }

    // Only a retained identity can bypass encoding. With a hash alone even a
    // collected object's replacement could arrive in the same bucket.
    private bool Reuse(Segments segments, int column, object value)
    {
        int hash = Identity(segments, column, value);
        var slots = segments.Table;
        for (int i = 0; i < slots.Length; i++)
        {
            ref var slot = ref slots[(hash + i) & (slots.Length - 1)];
            if (slot.Location == 0) { break; }
            if (slot.Hash != hash || !ReferenceEquals(slot.Value, value)) { continue; }
            int offset = slot.Location - 1;
            int length = Get(offset + 4);
            if (length > _scratch.Length - _length) { Grow((long)_length + length); }
            Stored(offset + segmentHeader)[..16].CopyTo(_scratch.AsSpan(_length));
            segments.Parts[segments.Count++] = new Part(_length, length, hash, offset, column);
            segments.Hits++;
            _length += length;
            return true;
        }
        return false;
    }

    private void Share(int column, object value, int start, long budget)
    {
        var segments = Sharing;
        if (segments is null)
        {
            try { segments = CreateSegments(budget); }
            catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure)) { return; }
        }
        int length = _length - start;
        var bytes = _scratch.AsSpan(start, length);
        int hash = Content(segments, column, bytes);
        var slots = segments.Table;
        for (int i = 0; i < slots.Length; i++)
        {
            ref var slot = ref slots[(hash + i) & (slots.Length - 1)];
            if (slot.Location == 0) { break; }
            if (slot.Hash != hash) { continue; }
            int offset = slot.Location - 1;
            if (Get(offset + 12) != column || Get(offset + 4) != length ||
                !bytes.SequenceEqual(Stored(offset + segmentHeader)[..length])) { continue; }
            segments.Parts[segments.Count++] = new Part(start, length, hash, offset, column);
            if (slot.Value is null) { KeepReference(segments, column, value, offset); }
            return;
        }
        if (!HasRoom(segments)) { return; }
        segments.Parts[segments.Count++] = new Part(start, length, hash, -1, column);
        segments.New++;
    }

    private bool HasRoom(Segments segments)
    {
        int length = segments.Table.Length;
        return segments.Entries + segments.New < length - length / 5 || GrowTable(segments);
    }

    // One object for each segment. Rows that each decode an equal value of their own would
    // otherwise fill the allowance with objects that never come again.
    private void KeepReference(Segments segments, int column, object value, int offset)
    {
        long charge = SqlHashJoinTable.ValueBytes(value) + SqlSelectMemory.WideValueEntryBytes;
        if (charge > segments.Limit - segments.ReferenceBytes || !HasRoom(segments)) { return; }
        try { Charge(charge); }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure))
        { DropReferences(); return; }
        segments.Table[Get(offset + 8)].Value = _kept;
        Insert(segments.Table, new Slot { Hash = Identity(segments, column, value), Value = value, Location = offset + 1 });
        segments.Entries++;
        segments.ReferenceBytes += charge;
    }

    internal bool DropReferences()
    {
        if (Sharing is not { } segments) { return false; }
        segments.Limit = 0;
        // A recovery fills slots without a charge, so the count alone does not say that they are empty.
        for (int i = 0; i < segments.Table.Length; i++)
        {
            if ((i & 1023) == 0) { _token.ThrowIfCancellationRequested(); }
            segments.Table[i].Value = null;
        }
        if (segments.ReferenceBytes == 0) { return false; }
        Return(segments.ReferenceBytes);
        segments.ReferenceBytes = 0;
        return true;
    }

    private bool GrowTable(Segments segments)
    {
        if (segments.Full) { return false; }
        int length = segments.Table.Length;
        if (!TryReserve(24L + 32L * length)) { segments.Full = true; return false; }
        var slots = new Slot[length * 2];
        for (int i = 0; i < length; i++)
        {
            if ((i & 1023) == 0) { _token.ThrowIfCancellationRequested(); }
            var slot = segments.Table[i];
            if (slot.Location <= 0) { continue; }
            int index = Insert(slots, slot);
            if (!IsReference(slot)) { Set(slot.Location - 1 + 8, index); }
        }
        segments.Table = slots;
        Return(24L + 16L * length);
        return true;
    }

    private static int Insert(Slot[] slots, Slot slot)
    {
        int at = slot.Hash & (slots.Length - 1);
        while (slots[at].Location > 0) { at = (at + 1) & (slots.Length - 1); }
        slots[at] = slot;
        return at;
    }

    private void ExpandPending()
    {
        if (Sharing is not { Count: > 0 } segments) { return; }
        foreach (var part in segments.Parts.AsSpan(0, segments.Count))
        {
            if (part.Offset < 0) { continue; }
            Stored(part.Offset + segmentHeader + 16)[..(part.Length - 16)].CopyTo(_scratch.AsSpan(part.Start + 16));
        }
    }

    private void ReleaseSegments()
    {
        if (Sharing is not { } segments) { return; }
        _backing = null;
        Return(Segments.Bytes(segments.Parts.Length, segments.Table.Length) + segments.ReferenceBytes);
    }

    // A negative length introduces a list of literals and links. Each link
    // consumes one column starting at its seventeenth byte, regardless of the
    // preceding columns' widths. Reserve the entire append before changing counts.
    private Record SaveLinked(Record record, Segments segments)
    {
        var parts = segments.Parts.AsSpan(0, segments.Count);
        long size = 4;
        int cursor = 16;
        foreach (var part in parts)
        {
            if (part.Offset < 0) { size += segmentHeader + (long)part.Length; }
            int literal = part.Start + 16 - cursor;
            if (literal > 0) { size += 4L + literal; }
            size += 4;
            cursor = part.Start + part.Length;
        }
        if (cursor < _length) { size += 4L + _length - cursor; }
        if (_end - _used < size)
        {
            // A linked row normally has successors. Start with room for their
            // literals, and allow a window to finish in its last doubling.
            long target = 2L * _tails.Length;
            if (_tails.Length == 0) { target = Types is null ? 1024 : Math.Min(1024L, 128L * _records.Length); }
            if (Types is not null && _count > 0 && _count >= _records.Length / 3)
            {
                long estimate = (long)_records.Length * (_stored / _count + 1L);
                if (estimate > target && estimate - target <= target / 8) { target = estimate; }
            }
            AddRoom(size, target);
        }
        foreach (ref var part in parts)
        {
            int offset = part.Offset;
            if (offset < 0)
            {
                offset = _used;
                int index = Insert(segments.Table, new Slot { Hash = part.Hash, Location = offset + 1 });
                segments.Entries++;
                Set(offset, 1);
                Set(offset + 4, part.Length);
                Set(offset + 8, index);
                Set(offset + 12, part.Column);
                _scratch.AsSpan(part.Start, part.Length).CopyTo(Stored(offset + segmentHeader));
                _used += segmentHeader + part.Length;
                part = part with { Offset = offset };
            }
            else
            {
                int users = Get(offset);
                if (users == 0) { _garbage -= segmentHeader + part.Length; }
                Set(offset, users + 1);
            }
        }
        int tail = _used;
        Set(_used, ~(_length - 16));
        _used += 4;
        cursor = 16;
        foreach (var part in parts)
        {
            Literal(cursor, part.Start + 16 - cursor);
            Set(_used, ~part.Offset);
            _used += 4;
            cursor = part.Start + part.Length;
        }
        Literal(cursor, _length - cursor);
        _stored += (int)size;
        return record with { Tail = tail };
    }

    private void Literal(int start, int count)
    {
        if (count == 0) { return; }
        Set(_used, count);
        _scratch.AsSpan(start, count).CopyTo(Stored(_used + 4));
        _used += 4 + count;
    }
}
