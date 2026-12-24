using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

// Row effects use the space of the two lengths for their owner, keeping the same
// 17-byte undo charge. The final byte's high bit distinguishes a fixed-size
// row from the positive Int32 length that ends every other effect. A row
// carries the displaced owner bit in its kind byte, keeping both ids intact.
[DebuggerDisplay("UndoLedger")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class UndoLedger : IDisposable
{
    internal const int DefaultLimit = 64 * 1024 * 1024;
    internal const int ChunkSize = 16 * 1024;
    internal const int SideCharge = 256;
    private const byte sideId = byte.MaxValue;
    private const byte highBit = 0x80;
    private const int rowSize = sizeof(byte) + 2 * sizeof(ulong);
    private const int prefixSize = sizeof(byte) + sizeof(int);
    private const int indexHeaderSize = prefixSize + sizeof(ulong) + sizeof(byte);
    private readonly ArrayPool<byte> _pool;
    private readonly int _limit;
    // Start small for a single write against one index. Grow only on demand.
    private readonly List<byte[]> _chunks = new(1);
    private List<(int Position, RecordVersionIndex Index)>? _adapters;
    private List<(int Position, RecordVersionIndex Index)>? _side;
    private int _capacity;

    internal UndoLedger(int limit, ArrayPool<byte> pool)
    {
        _limit = limit;
        _pool = pool;
    }

    internal int Position { get; private set; }
    internal int Count { get; private set; }
    internal int SideCount => _side?.Count ?? 0;
    internal int AdapterCount => _adapters?.Count ?? 0;
    internal long Bytes => _capacity + (long)SideCount * SideCharge;

    internal void Append(Entry entry)
    {
        bool memory = entry.Kind == Kind.Memory;
        bool indexed = entry.Kind is Kind.IndexEntryCreated or Kind.IndexEntryTombstoned;
        byte id = sideId;
        bool register = false;
        if (indexed)
        {
            // Usually one or two identities. Stay off GetHashCode during apply.
            // Hashing belongs to the duplicate lookup outside the apply gate.
            for (int i = 0; i < AdapterCount; i++)
            {
                if (Equals(_adapters![i].Index, entry.Index)) { id = (byte)i; break; }
            }
        }
        if (indexed && id == sideId)
        {
            // Empty-key before-images are normally unique. Keep them out of the
            // identity table unless we see the same adapter again. A stream of
            // unrelated keyed adapters also falls back to charged slots once full.
            register = AdapterCount < sideId && (!entry.Key.IsEmpty || entry.Location != 0 ||
                SeenRecently(entry.Index!));
            id = register ? (byte)AdapterCount : sideId;
        }

        bool row = IsRow(entry.Kind);
        bool side = memory || indexed && id == sideId;
        int header = row ? rowSize : memory ? prefixSize : indexHeaderSize;
        if (side) { header += sizeof(int); }
        long end = (long)Position + header + (row ? 0 : (long)entry.Key.Length + sizeof(int));
        int extra = side ? SideCharge : 0;
        if (end > _limit || Bytes + extra > _limit) { throw Refusal(); }

        // Rent before publishing any reference or length. A refused record owns
        // nothing, including when its key needed several chunks.
        int oldChunks = _chunks.Count;
        try
        {
            int required = ChunksFor((int)end);
            if (Bytes + extra + (long)(required - oldChunks) * ChunkSize > _limit) { throw Refusal(); }
            while (_chunks.Count < required)
            {
                _chunks.EnsureCapacity(_chunks.Count + 1);
                var chunk = _pool.Rent(ChunkSize);
                if (Bytes + extra + chunk.Length > _limit)
                {
                    _pool.Return(chunk, clearArray: true);
                    throw Refusal();
                }
                _chunks.Add(chunk);
                _capacity += chunk.Length;
            }

            Span<byte> bytes = stackalloc byte[indexHeaderSize + sizeof(int)];
            bytes[0] = (byte)entry.Kind;
            if (row)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(bytes[1..], entry.Location);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes[(1 + sizeof(ulong))..], entry.OwnerId);
                bytes[0] |= (byte)(bytes[rowSize - 1] & highBit);
                bytes[rowSize - 1] |= highBit;
                Write(Position, bytes[..rowSize]);
            }
            else
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes[1..], (int)end - Position);
                if (indexed)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes[prefixSize..], entry.Location);
                    bytes[indexHeaderSize - 1] = id;
                }
                if (side) { BinaryPrimitives.WriteInt32LittleEndian(bytes[(header - sizeof(int))..], SideCount); }
                Write(Position, bytes[..header]);
                Write(Position + header, entry.Key.Span);
                Write((int)end - sizeof(int), bytes[1..prefixSize]);
            }

            if (register)
            {
                (_adapters ??= new(1)).Add((Position, entry.Index!));
            }
            if (side) { (_side ??= []).Add((Position, entry.Index!)); }
            Position = (int)end;
            Count++;
        }
        catch
        {
            ReturnChunks(oldChunks);
            throw;
        }
    }

    private static bool IsRow(Kind kind) => kind is Kind.Created or Kind.Tombstoned;
    internal int Previous(int end)
        => end - ((ReadByte(end - 1) & highBit) != 0 ? rowSize : ReadInt32(end - sizeof(int)));
    internal int Next(int start) => start + (IsRow(KindAt(start)) ? rowSize : ReadInt32(start + 1));
    internal Kind KindAt(int start) => (Kind)(ReadByte(start) & ~highBit);

    internal Entry Read(int start, bool includeKey = true)
    {
        var kind = KindAt(start);
        int offset = start + (IsRow(kind) ? 1 : prefixSize);
        if (kind == Kind.Memory) { return new Entry(kind, 0, _side![ReadInt32(offset)].Index); }
        Span<byte> encoded = stackalloc byte[sizeof(ulong)];
        Copy(offset, encoded);
        ulong location = BinaryPrimitives.ReadUInt64LittleEndian(encoded);
        offset += sizeof(ulong);
        if (IsRow(kind))
        {
            Copy(offset, encoded);
            encoded[^1] = (byte)((encoded[^1] & ~highBit) | (ReadByte(start) & highBit));
            return new Entry(kind, location, OwnerId: BinaryPrimitives.ReadUInt64LittleEndian(encoded));
        }

        byte id = ReadByte(offset++);
        RecordVersionIndex index;
        if (id == sideId)
        {
            index = _side![ReadInt32(offset)].Index;
            offset += sizeof(int);
        }
        else { index = _adapters![id].Index; }
        int length = includeKey ? Next(start) - sizeof(int) - offset : 0;
        if (length == 0) { return new Entry(kind, location, index); }
        if (length <= ChunkSize - offset % ChunkSize)
        { return new Entry(kind, location, index, _chunks[offset / ChunkSize].AsMemory(offset % ChunkSize, length)); }
        var key = new byte[length];
        Copy(offset, key);
        return new Entry(kind, location, index, key);
    }

    internal void Truncate(int position)
    {
        while (Position > position)
        {
            Position = Previous(Position);
            Count--;
        }
        while (SideCount != 0 && _side![^1].Position >= position) { _side.RemoveAt(_side.Count - 1); }
        if (SideCount == 0) { _side = null; }
        while (AdapterCount != 0 && _adapters![^1].Position >= position)
        {
            _adapters.RemoveAt(_adapters.Count - 1);
        }
        ReturnChunks(ChunksFor(position));
    }

    public void Dispose()
    {
        _side = null;
        _adapters = null;
        Position = Count = 0;
        ReturnChunks(0);
    }

    // A stable adapter may also use a zero reference and an empty key. Look
    // back a bounded distance so distinct closures never cause a quadratic scan.
    private bool SeenRecently(RecordVersionIndex index)
    {
        int stop = Math.Max(0, SideCount - 16);
        for (int i = SideCount - 1; i >= stop; i--)
        {
            if (Equals(_side![i].Index, index)) { return true; }
        }
        return false;
    }

    private TransactionUndoLimitException Refusal() => new(_limit, Bytes);

    private static int ChunksFor(int length) => length == 0 ? 0 : 1 + (length - 1) / ChunkSize;

    private void ReturnChunks(int keep)
    {
        while (_chunks.Count > keep)
        {
            var chunk = _chunks[^1];
            _chunks.RemoveAt(_chunks.Count - 1);
            _capacity -= chunk.Length;
            _pool.Return(chunk, clearArray: true);
        }
    }

    private byte ReadByte(int offset) => _chunks[offset / ChunkSize][offset % ChunkSize];

    private int ReadInt32(int offset)
    {
        Span<byte> encoded = stackalloc byte[sizeof(int)];
        Copy(offset, encoded);
        return BinaryPrimitives.ReadInt32LittleEndian(encoded);
    }

    private void Copy(int offset, Span<byte> target)
    {
        while (!target.IsEmpty)
        {
            int size = Math.Min(target.Length, ChunkSize - offset % ChunkSize);
            _chunks[offset / ChunkSize].AsSpan(offset % ChunkSize, size).CopyTo(target);
            target = target[size..];
            offset += size;
        }
    }

    private void Write(int offset, ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            int size = Math.Min(source.Length, ChunkSize - offset % ChunkSize);
            source[..size].CopyTo(_chunks[offset / ChunkSize].AsSpan(offset % ChunkSize));
            source = source[size..];
            offset += size;
        }
    }

    internal enum Kind : byte
    {
        Created,
        Tombstoned,
        IndexEntryCreated,
        IndexEntryTombstoned,
        Memory,
    }

    internal readonly record struct Entry(Kind Kind, ulong Location,
        RecordVersionIndex? Index = null, ReadOnlyMemory<byte> Key = default, ulong OwnerId = 0);

    private sealed class DebugView
    {
        public DebugView(UndoLedger value) { _ = value; }
    }
}
