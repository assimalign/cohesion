using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// A borrowed dictionary page is released before the value is decoded. Preserve its
// physical provenance independently of the owned bytes for a precise damage report.
internal readonly record struct PostingValue(long PageId, byte[]? Data)
{
    internal byte[] Bytes => Data ?? [];
}

// The order is local to one reference and survives freezing. The first version's
// zero order takes no space. A continuation always denotes an inclusive lower bound.
internal readonly record struct PostingPosition(ulong Reference, ulong Order) : IComparable<PostingPosition>
{
    internal static PostingPosition Last => new(ulong.MaxValue, ulong.MaxValue);

    public int CompareTo(PostingPosition other)
    {
        int compared = Reference.CompareTo(other.Reference);
        return compared == 0 ? Order.CompareTo(other.Order) : compared;
    }

    internal bool TryNext(out PostingPosition next)
    {
        if (Order < ulong.MaxValue) { next = new(Reference, Order + 1); return true; }
        if (Reference < ulong.MaxValue) { next = new(Reference + 1, 0); return true; }
        next = default;
        return false;
    }
}

internal readonly record struct PostingRecord(ulong Reference, ulong Order, ulong Writer, ulong Deleter, ReadOnlyMemory<byte> Payload)
{
    internal PostingPosition Position => new(Reference, Order);
    public ulong DeleteOrder { get; init; }
}

internal sealed partial class PostingTree
{
    private const int MaxPayloadLength = PostingIndex.MaxPayloadLength;
    // The dictionary takes no longer value. A list of its own page would leave most of that page empty.
    internal const int InlineLimit = BTreeIndex.MaxPayloadLength;
    private const uint StateMagic = 0x54534c50; // PLST
    private const uint PageMagic = 0x54534750; // PGST
    internal const byte Version = 3;
    private const int StateHeader = 16;
    private const int UndoFloorBytes = 2 * sizeof(ulong);
    private const int PageHeader = 32;
    private const int EdgeSize = 24;
    private const int PageBytes = Storage.Units.Page.Size - Storage.Units.Page.HeaderSize;
    private const int EdgeCapacity = (PageBytes - PageHeader) / EdgeSize;
    private const byte Leaf = 0;
    private const byte Branch = 1;
    private const byte Free = 2;
    private const int DepthLimit = 64;
    // Pages one maintenance visit returns to storage for an emptied term.
    internal const int ReleaseLimit = 16;

    // Byte 5 in term state distinguishes the compressed inline stream from its tree.
    internal long GetCount(PostingValue value) => OpenState(value).Count;
    internal ulong UndoFloor(PostingValue value) => OpenState(value).UndoFloor;

    // A new version takes no ordinal below UndoFloor. UndoWriter is the newest writer whose
    // undo raised it. Both are zero for a term without an undo.
    private readonly record struct State(long Count, long Root, long FreeHead, ulong UndoFloor, ulong UndoWriter);
    private readonly record struct Edge(PostingPosition Maximum, long Page);
    private readonly record struct Step(long Page, int Slot);

    private State OpenState(PostingValue value)
    {
        if (value.Data is not { } bytes) { return default; }
        if (bytes.Length < StateHeader || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != StateMagic)
        { throw Corrupt(value.PageId, 0); }
        if (bytes[4] != Version || bytes[5] > 1 || bytes[6] > 1 || bytes[7] != 0)
        {
            throw Corrupt(value.PageId, bytes[4]);
        }
        long count = ReadLong(bytes, 8);
        if (count < 0) { throw Corrupt(value.PageId); }
        int end = bytes.Length - (bytes[6] == 0 ? 0 : UndoFloorBytes);
        if (end < StateHeader) { throw Corrupt(value.PageId); }
        ulong floor = bytes[6] == 0 ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(end));
        ulong writer = bytes[6] == 0 ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(end + sizeof(ulong)));
        if (bytes[5] == 0)
        {
            if (bytes.Length > InlineLimit || count > (end - StateHeader) / 2) { throw Corrupt(value.PageId); }
            return new(count, 0, 0, floor, writer);
        }
        if (end != 32) { throw Corrupt(value.PageId); }
        long root = ReadLong(bytes, 16);
        long free = ReadLong(bytes, 24);
        if (root <= 0 || free < 0) { throw Corrupt(value.PageId); }
        return new(count, root, free, floor, writer);
    }

    private static ReadOnlyMemory<byte> InlineData(byte[] bytes) => bytes.Length == 0 ? ReadOnlyMemory<byte>.Empty :
        bytes.AsMemory(StateHeader, bytes.Length - StateHeader - (bytes[6] == 0 ? 0 : UndoFloorBytes));

    private static int FloorSize(State state) => state.UndoFloor == 0 ? 0 : UndoFloorBytes;

    private static byte[] NewState(State state, int size)
    {
        var bytes = new byte[size + FloorSize(state)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, StateMagic);
        bytes[4] = Version;
        bytes[5] = state.Root == 0 ? (byte)0 : (byte)1;
        if (state.UndoFloor != 0)
        {
            bytes[6] = 1;
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(size), state.UndoFloor);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(size + sizeof(ulong)), state.UndoWriter);
        }
        WriteLong(bytes, 8, state.Count);
        if (state.Root != 0)
        {
            WriteLong(bytes, 16, state.Root);
            WriteLong(bytes, 24, state.FreeHead);
        }
        return bytes;
    }

    // A list that grew keeps an eighth of its length free behind the stream. The next postings then
    // change a few bytes of the entry in place, and the journal does not carry the whole list again.
    private static byte[] NewInline(State state, int size, int before)
    {
        int floor = FloorSize(state);
        int length = size + floor;
        if (length > before)
        {
            if (before != 0) { length = Math.Min(InlineLimit, length + length / 8); }
        }
        else if (length > before / 2) { length = before; }
        return NewState(state, length - floor);
    }

    private static int NumberSize(ulong value)
    {
        int bits = System.Numerics.BitOperations.Log2(value | 1) + 1;
        return (bits + 6) / 7;
    }

    private static ulong Descriptor(in PostingRecord entry) => (ulong)entry.Payload.Length << 3 |
        (entry.Order != 0 ? 4UL : 0) | (entry.Deleter != 0 ? 2UL : 0) | (entry.Writer != 0 ? 1UL : 0);

    private static int RecordSize(in PostingRecord entry, ulong previous) =>
        NumberSize(entry.Reference - previous) + NumberSize(Descriptor(entry)) + entry.Payload.Length +
        (entry.Order == 0 ? 0 : NumberSize(entry.Order)) +
        (entry.Writer == 0 ? 0 : NumberSize(entry.Writer)) +
        (entry.Deleter == 0 ? 0 : NumberSize(entry.Deleter) + NumberSize(entry.DeleteOrder));

    private static void Put(Span<byte> bytes, ref int at, ulong value)
    {
        while (value >= 128)
        {
            bytes[at++] = (byte)(value | 128);
            value >>= 7;
        }
        bytes[at++] = (byte)value;
    }

    private static void WriteRecord(Span<byte> bytes, ref int at, in PostingRecord entry, ulong previous)
    {
        Put(bytes, ref at, entry.Reference - previous);
        Put(bytes, ref at, Descriptor(entry));
        if (entry.Order != 0) { Put(bytes, ref at, entry.Order); }
        if (entry.Writer != 0) { Put(bytes, ref at, entry.Writer); }
        if (entry.Deleter != 0)
        {
            Put(bytes, ref at, entry.Deleter);
            Put(bytes, ref at, entry.DeleteOrder);
        }
        entry.Payload.Span.CopyTo(bytes[at..]);
        at += entry.Payload.Length;
    }

    private static int StreamSize(List<PostingRecord> entries, int start, int end)
    {
        ulong previous = 0;
        int size = 0;
        for (int i = start; i < end; i++)
        {
            var entry = entries[i];
            size += RecordSize(entry, previous);
            previous = entry.Reference;
        }
        return size;
    }

    private static int WriteStream(Span<byte> bytes, int at, List<PostingRecord> entries, int start, int end)
    {
        ulong previous = 0;
        for (int i = start; i < end; i++)
        {
            var entry = entries[i];
            WriteRecord(bytes, ref at, entry, previous);
            previous = entry.Reference;
        }
        return at;
    }

    private static long ReadLong(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]);
    private static void WriteLong(Span<byte> bytes, int offset, long value) => BinaryPrimitives.WriteInt64LittleEndian(bytes[offset..], value);
    private static int U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    private static void Put16(Span<byte> bytes, int offset, int value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes[offset..], checked((ushort)value));
    private static PostingPosition ReadPosition(ReadOnlySpan<byte> bytes, int offset) => new(
        BinaryPrimitives.ReadUInt64LittleEndian(bytes[offset..]), BinaryPrimitives.ReadUInt64LittleEndian(bytes[(offset + 8)..]));
    private static void WritePosition(Span<byte> bytes, int offset, PostingPosition position)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[offset..], position.Reference);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[(offset + 8)..], position.Order);
    }

    private static void Header(Span<byte> bytes, byte kind, int count, int used, PostingPosition maximum)
    {
        bytes[..PageHeader].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, PageMagic);
        bytes[4] = Version;
        bytes[5] = kind;
        Put16(bytes, 6, count);
        Put16(bytes, 8, used);
        WritePosition(bytes, 16, maximum);
    }

    private static Edge GetEdge(ReadOnlySpan<byte> bytes, int slot)
    {
        int offset = PageHeader + slot * EdgeSize;
        return new(ReadPosition(bytes, offset), ReadLong(bytes, offset + 16));
    }

    // Keeps payloads as borrowed spans while pinned. Cursor copies only the
    // visible result bytes. The edit path keeps one owned backing array per leaf.
    [DebuggerDisplay("Posting decoder")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private ref struct Decoder
    {
        private readonly PostingTree _tree;
        private readonly long _page;
        private readonly ReadOnlySpan<byte> _bytes;
        private PostingPosition _previous;
        private bool _started;
        private int _offset;

        internal Decoder(PostingTree tree, long page, ReadOnlySpan<byte> bytes, int offset = 0, PostingPosition previous = default)
        {
            _tree = tree;
            _page = page;
            _bytes = bytes;
            _offset = offset;
            _previous = previous;
            _started = offset != 0;
        }

        internal readonly int Offset => _offset;
        internal readonly PostingPosition Previous => _previous;
        // The free bytes of an inline list are zero.
        internal readonly bool HasDataLeft => _bytes[_offset..].ContainsAnyExcept((byte)0);

        internal PostingRecord Read(out int payloadStart, out int length)
        {
            ulong delta = Number();
            ulong descriptor = Number();
            if (descriptor >> 3 > MaxPayloadLength || delta > ulong.MaxValue - _previous.Reference)
            { throw _tree.Corrupt(_page); }

            ulong reference = _previous.Reference + delta;
            ulong order = (descriptor & 4) != 0 ? Number() : 0;
            ulong writer = (descriptor & 1) != 0 ? Number() : 0;
            ulong deleter = (descriptor & 2) != 0 ? Number() : 0;
            ulong deleteOrder = (descriptor & 2) != 0 ? Number() : 0;
            var position = new PostingPosition(reference, order);
            if (_started && position.CompareTo(_previous) <= 0) { throw _tree.Corrupt(_page); }
            length = (int)(descriptor >> 3);
            payloadStart = _offset;
            if (length > _bytes.Length - _offset) { throw _tree.Corrupt(_page); }
            _offset += length;
            _previous = position;
            _started = true;
            return new(reference, order, writer, deleter, default) { DeleteOrder = deleteOrder };
        }

        private ulong Number()
        {
            ulong result = 0;
            for (int shift = 0; shift <= 63 && _offset < _bytes.Length; shift += 7)
            {
                byte octet = _bytes[_offset++];
                if (shift == 63 && octet > 1) { break; }
                result |= (ulong)(octet & 127) << shift;
                if ((octet & 128) == 0) { return result; }
            }
            throw _tree.Corrupt(_page);
        }

        private sealed class DebugView
        {
            public DebugView(Decoder value) { _ = value; }
        }
    }

    private List<PostingRecord> Decode(ReadOnlyMemory<byte> bytes, int count, long page, bool inline)
    {
        var decoder = new Decoder(this, page, bytes.Span);
        var records = new List<PostingRecord>(count + 1);
        for (int i = 0; i < count; i++)
        {
            var record = decoder.Read(out int offset, out int length);
            records.Add(record with { Payload = bytes.Slice(offset, length) });
        }
        // A posting page tells the exact length of its stream. An inline list may have free bytes behind it.
        if (inline ? decoder.HasDataLeft : decoder.Offset != bytes.Length) { throw Corrupt(page); }
        return records;
    }
}
