using System;
using System.Buffers.Binary;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlByteOrder
{
    // A reader holds just the current run of contiguous bytes. Its logical
    // position can advance across several literals and shared columns.
    private struct TailReader
    {
        private readonly SqlByteOrder _order;
        private int _next;
        private int _remaining;
        private int _start;
        private int _length;
        internal int Segment { get; private set; }

        internal TailReader(SqlByteOrder order, int tail)
        {
            _order = order;
            Segment = -1;
            if (tail < 0) { return; }
            int size = order.Get(tail);
            if (size >= 0)
            {
                _start = tail + 4;
                _length = size;
                return;
            }
            _next = tail + 4;
            _remaining = ~size;
            Next();
        }

        internal readonly ReadOnlySpan<byte> Bytes => _length == 0 ? [] : _order.Stored(_start)[.._length];
        internal readonly int Position => _start;
        internal readonly int Length => _length;

        internal void Advance(int size)
        {
            _length -= size;
            _start += size;
            if (_length == 0 && _remaining > 0) { Next(); }
        }

        private void Next()
        {
            int item = _order.Get(_next);
            _next += 4;
            if (item < 0)
            {
                Segment = ~item;
                _start = Segment + segmentHeader + 16;
                _length = _order.Get(Segment + 4) - 16;
            }
            else
            {
                Segment = -1;
                _start = _next;
                _length = item;
                _next += item;
            }
            _remaining -= _length;
        }
    }

    private int CompareTails(int a, int b, int limit = int.MaxValue)
    {
        if (a < 0 || b < 0) { return (a >= 0).CompareTo(b >= 0); }
        int left = Get(a), right = Get(b);
        if ((left | right) >= 0)
        {
            return Stored(a + 4)[..Math.Min(limit, left)].SequenceCompareTo(Stored(b + 4)[..Math.Min(limit, right)]);
        }
        return CompareParts(a, b, limit);
    }

    private int CompareParts(int a, int b, int limit)
    {
        var left = new TailReader(this, a);
        var right = new TailReader(this, b);
        while (left.Length != 0 && right.Length != 0)
        {
            int count = Math.Min(limit, Math.Min(left.Length, right.Length));
            if (left.Position != right.Position)
            {
                int result = left.Bytes[..count].SequenceCompareTo(right.Bytes[..count]);
                if (result != 0) { return result; }
            }
            if ((limit -= count) == 0) { return 0; }
            left.Advance(count);
            right.Advance(count);
        }
        return left.Length.CompareTo(right.Length);
    }

    private void CopyTail(int tail, Span<byte> destination)
    {
        var reader = new TailReader(this, tail);
        while (reader.Length != 0)
        {
            reader.Bytes.CopyTo(destination);
            destination = destination[reader.Length..];
            reader.Advance(reader.Length);
        }
    }

    private void Discard(int offset)
    {
        int length = Get(offset);
        if (length >= 0) { _garbage += 4 + length; return; }
        int remaining = ~length;
        int cursor = offset + 4;
        while (remaining > 0)
        {
            int item = Get(cursor);
            cursor += 4;
            if (item > 0)
            {
                remaining -= item;
                cursor += item;
                continue;
            }
            int segment = ~item;
            int users = Get(segment) - 1;
            Set(segment, users);
            int bytes = Get(segment + 4);
            if (users == 0) { _garbage += segmentHeader + bytes; }
            remaining -= bytes - 16;
        }
        _garbage += cursor - offset;
    }

    // During compaction a negative user count in the old buffer is the
    // complement of the new segment address. Each live segment moves once.
    private int CopyLive(int offset, byte[] next, ref int end)
    {
        int length = Get(offset);
        if (length >= 0)
        {
            int start = end;
            Stored(offset)[..(length + 4)].CopyTo(next.AsSpan(end));
            end += length + 4;
            return start;
        }
        int cursor = offset + 4;
        int remaining = ~length;
        while (remaining > 0)
        {
            int item = Get(cursor);
            if (item > 0)
            {
                cursor += 4 + item;
                remaining -= item;
                continue;
            }
            int segment = ~item;
            int bytes = Get(segment + 4);
            if (Get(segment) > 0)
            {
                Stored(segment)[..(segmentHeader + bytes)].CopyTo(next.AsSpan(end));
                Set(segment, ~end);
                end += segmentHeader + bytes;
            }
            Set(cursor, Get(segment));
            remaining -= bytes - 16;
            cursor += 4;
        }
        int tail = end;
        Stored(offset)[..(cursor - offset)].CopyTo(next.AsSpan(end));
        end += cursor - offset;
        return tail;
    }

    private void FixTable(Segments segments, byte[] next)
    {
        for (int i = 0; i < segments.Table.Length; i++)
        {
            if ((i & 1023) == 0) { _token.ThrowIfCancellationRequested(); }
            ref var slot = ref segments.Table[i];
            if (slot.Location <= 0) { continue; }
            int moved = Get(slot.Location - 1);
            if (moved < 0) { slot.Location = moved; continue; }
            if (IsReference(slot))
            {
                long charge = SqlHashJoinTable.ValueBytes(slot.Value!) + SqlSelectMemory.WideValueEntryBytes;
                Return(charge);
                segments.ReferenceBytes -= charge;
            }
            slot = default;
            segments.Entries--;
        }
        // Rebuild in place. A negative location has yet to be inserted and
        // can be displaced. No deleted buckets accumulate across compactions.
        var table = segments.Table;
        for (int i = 0; i < table.Length; i++)
        {
            if ((i & 1023) == 0) { _token.ThrowIfCancellationRequested(); }
            var slot = table[i];
            if (slot.Location >= 0) { continue; }
            table[i] = default;
            do
            {
                int index = slot.Hash & (table.Length - 1);
                while (table[index].Location > 0) { index = (index + 1) & (table.Length - 1); }
                slot.Location = -slot.Location;
                (table[index], slot) = (slot, table[index]);
                if (!IsReference(table[index])) { BinaryPrimitives.WriteInt32LittleEndian(next.AsSpan(table[index].Location - 1 + 8), index); }
            } while (slot.Location < 0);
        }
    }

    internal int FirstLinkForTest(int record)
    {
        int tail = At(record).Tail;
        if (tail < 0 || Get(tail) >= 0) { return -1; }
        return 16 + Math.Max(0, Get(tail + 4));
    }

    internal int SegmentUsersForTest(int record, int column)
    {
        int segment = SegmentFor(At(record).Tail, column);
        return segment < 0 ? 0 : Get(segment);
    }

    private int SegmentFor(int tail, int column)
    {
        if (tail < 0 || Get(tail) >= 0) { return -1; }
        var reader = new TailReader(this, tail);
        while (reader.Length > 0)
        {
            if (reader.Segment >= 0 && Get(reader.Segment + 12) == column) { return reader.Segment; }
            reader.Advance(reader.Length);
        }
        return -1;
    }

    internal int GarbageForTest => _garbage;
    internal int ReusesForTest => Sharing?.Hits ?? 0;
    internal long ReferencesForTest => Sharing?.ReferenceBytes ?? 0;
    internal void ForceHashForTest(int value) => CreateSegments(0).TestHash = value;
}
