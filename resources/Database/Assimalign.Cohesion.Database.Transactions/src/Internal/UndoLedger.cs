using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

// Row effects use the space of the two lengths for their owner, keeping the same
// 17-byte undo charge. The final byte's high bit distinguishes a fixed-size
// row from the positive Int32 length that ends every other effect. A row
// carries the displaced owner bit in its kind byte, keeping both ids intact.
// The stream is a grid of equal chunks. The oldest full chunks move to temporary files
// once memory reaches the budget, so a position addresses both sides in the same way.
[DebuggerDisplay("UndoLedger")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class UndoLedger : IDisposable
{
    internal const int ChunkSize = 16 * 1024;
    internal const int SideCharge = 256;
    private const long longestWalk = 4 * 1024 * 1024;
    private const byte sideId = byte.MaxValue;
    private const byte highBit = 0x80;
    private const int rowSize = sizeof(byte) + 2 * sizeof(ulong);
    private const int prefixSize = sizeof(byte) + sizeof(int);
    private const int indexHeaderSize = prefixSize + sizeof(ulong) + sizeof(byte);
    private readonly UndoLedgerBudget _budget;
    // The chunks in memory, after the spilled ones. Start small for a single write
    // against one index. Grow only on demand.
    private readonly List<byte[]> _chunks = new(1);
    private List<Adapter>? _adapters;
    private List<(long Position, RecordVersionIndex Index)>? _side;
    private UndoSpill? _spill;
    private long _capacity;

    internal UndoLedger(UndoLedgerBudget budget)
    {
        _budget = budget;
    }

    internal Mark End { get; private set; }
    internal long Position => End.Position;
    internal long Count => End.Count;
    internal int SideCount => _side?.Count ?? 0;
    internal int AdapterCount => _adapters?.Count ?? 0;

    // Where the first tombstone is. A stream without one spares its readers the walk.
    internal long FirstTombstone { get; private set; } = long.MaxValue;

    // The bytes in memory. The files hold the rest.
    internal long Bytes => _capacity + (long)SideCount * SideCharge;
    internal long SpilledBytes => _spill?.Bytes ?? 0;
    private int SpilledChunks => _spill?.ChunkCount ?? 0;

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
        long start = Position;
        int size = header + (row ? 0 : checked(entry.Key.Length + sizeof(int)));
        int extra = side ? SideCharge : 0;

        // Reserve before publishing any reference or length. A refused record owns
        // nothing, including when its key needed several chunks.
        int keep = ChunksFor(start);
        try
        {
            if (side) { Reserve(extra); }
            if (SpilledChunks == keep && start % ChunkSize != 0) { LoadTail(extra); }
            for (int required = ChunksFor(start + size); SpilledChunks + _chunks.Count < required;) { AddChunk(extra); }

            Span<byte> bytes = stackalloc byte[indexHeaderSize + sizeof(int)];
            bytes[0] = (byte)entry.Kind;
            if (row)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(bytes[1..], entry.Location);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes[(1 + sizeof(ulong))..], entry.OwnerId);
                bytes[0] |= (byte)(bytes[rowSize - 1] & highBit);
                bytes[rowSize - 1] |= highBit;
                Write(start, bytes[..rowSize]);
            }
            else
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes[1..], size);
                if (indexed)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes[prefixSize..], entry.Location);
                    bytes[indexHeaderSize - 1] = id;
                }
                if (side) { BinaryPrimitives.WriteInt32LittleEndian(bytes[(header - sizeof(int))..], SideCount); }
                Write(start, bytes[..header]);
                Write(start + header, entry.Key.Span);
                Write(start + size - sizeof(int), bytes[1..prefixSize]);
            }

            if (register) { (_adapters ??= new(1)).Add(new Adapter(start, start, entry.Index!)); }
            else if (id != sideId) { CollectionsMarshal.AsSpan(_adapters)[id].Last = start; }
            if (side) { (_side ??= []).Add((start, entry.Index!)); }
            if (IsTombstone(entry.Kind) && FirstTombstone > start) { FirstTombstone = start; }
            End = new Mark(start + size, Count + 1);
        }
        catch
        {
            ReturnChunks(keep);
            throw;
        }
    }

    private static bool IsRow(Kind kind) => kind is Kind.Created or Kind.Tombstoned;
    internal static bool IsTombstone(Kind kind) => kind is Kind.Tombstoned or Kind.IndexEntryTombstoned;
    internal Mark Previous(Mark end) => new(end.Position - ((ReadByte(end.Position - 1) & highBit) != 0
        ? rowSize : ReadInt32(end.Position - sizeof(int))), end.Count - 1);
    internal long Next(long start) => start + (IsRow(KindAt(start)) ? rowSize : ReadInt32(start + 1));
    internal Kind KindAt(long start) => (Kind)(ReadByte(start) & ~highBit);

    // A key inside one chunk is not copied. It stays valid until the next read of the ledger.
    internal Entry Read(long start)
    {
        var kind = KindAt(start);
        long offset = start + (IsRow(kind) ? 1 : prefixSize);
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
        int length = (int)(Next(start) - sizeof(int) - offset);
        if (length == 0) { return new Entry(kind, location, index); }
        if (length <= ChunkSize - offset % ChunkSize)
        { return new Entry(kind, location, index, Chunk(offset).AsMemory((int)(offset % ChunkSize), length)); }
        var key = new byte[length];
        Copy(offset, key);
        return new Entry(kind, location, index, key);
    }

    // Reads the entries that adapters of one type created, from a position on. The adapters know their
    // first and last entry, so the walk skips what comes before and after. A full adapter table does not
    // know about the entries that keep their adapter aside, so everything is walked then. A rollback waits
    // for the call, so it stops after a stretch of the stream even when it found nothing.
    internal int ReadCreated<TIndex>(ref long position, Span<(TIndex Index, ulong Location, long Position)> entries,
        Span<ReadOnlyMemory<byte>> keys = default)
        where TIndex : RecordVersionIndex
    {
        long first = AdapterCount == sideId ? 0 : long.MaxValue;
        long last = AdapterCount == sideId ? Position : -1;
        for (int i = 0; i < AdapterCount; i++)
        {
            if (_adapters![i].Index is not TIndex) { continue; }
            first = Math.Min(first, _adapters[i].First);
            last = Math.Max(last, _adapters[i].Last);
        }

        int count = 0;
        long start = Math.Max(position, first);
        long stop = Math.Min(Math.Min(last + 1, Position), Math.Min(start, Position) + longestWalk);
        while (count < entries.Length && start < stop)
        {
            if (KindAt(start) == Kind.IndexEntryCreated && IndexAt(start) is TIndex index)
            {
                // The next read can move the chunk of a key out of memory, so the caller gets a copy.
                if (!keys.IsEmpty) { keys[count] = Read(start).Key.ToArray(); }
                entries[count++] = (index, ReadUInt64(start + prefixSize), start);
            }
            start = Next(start);
        }
        position = start > last ? Position : start;
        return count;
    }

    private RecordVersionIndex IndexAt(long start)
    {
        byte id = ReadByte(start + indexHeaderSize - 1);
        return id == sideId ? _side![ReadInt32(start + indexHeaderSize)].Index : _adapters![id].Index;
    }

    // Restores the memory that belongs to the entries after a mark. An adapter runs once for all
    // its entries, and nothing is read. Only the before-images of an adapter that restores its
    // entries are in the stream, and a statement can have pushed them to a file.
    internal void RestoreMemory(Mark mark, TransactionSequence writer)
    {
        bool walk = false;
        for (int i = SideCount - 1; i >= 0 && _side![i].Position >= mark.Position; i--)
        {
            _side[i].Index.StatementRolledBack();
            walk |= _side[i].Index.RestoresEntries;
        }
        for (int i = AdapterCount - 1; i >= 0; i--)
        {
            if (_adapters![i].Last < mark.Position) { continue; }
            _adapters[i].Index.StatementRolledBack();
            walk |= _adapters[i].Index.RestoresEntries;
        }
        for (var end = End; walk && end.Position > mark.Position;)
        {
            end = Previous(end);
            if (KindAt(end.Position) != Kind.IndexEntryCreated) { continue; }
            var entry = Read(end.Position);
            if (entry.Index!.RestoresEntries) { entry.Index.EntryRolledBack(entry.Key, entry.Location, writer); }
        }
    }

    // Forgets the entries after a mark without reading one.
    internal void Truncate(Mark mark)
    {
        long position = mark.Position;
        End = mark;
        if (FirstTombstone >= position) { FirstTombstone = long.MaxValue; }
        while (SideCount != 0 && _side![^1].Position >= position) { _side.RemoveAt(_side.Count - 1); }
        if (SideCount == 0) { _side = null; }
        while (AdapterCount != 0 && _adapters![^1].First >= position)
        {
            _adapters.RemoveAt(_adapters.Count - 1);
        }
        foreach (ref var adapter in CollectionsMarshal.AsSpan(_adapters))
        {
            if (adapter.Last >= position) { adapter.Last = position - 1; }
        }
        int keep = ChunksFor(position);
        ReturnChunks(keep);
        _spill?.Truncate(keep);
    }

    public void Dispose()
    {
        _side = null;
        _adapters = null;
        End = default;
        FirstTombstone = long.MaxValue;
        _spill?.Dispose();
        _spill = null;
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

    // Makes room for more bytes in memory. The oldest full chunks leave it when it is full.
    private void Reserve(int bytes)
    {
        if (Bytes + SpilledBytes + bytes > _budget.Total)
        { throw new TransactionUndoLimitException(_budget.Total, Bytes + SpilledBytes); }
        if (Bytes + bytes <= _budget.Memory) { return; }
        Spill();
        if (Bytes + bytes > _budget.Memory) { throw new TransactionUndoLimitException(_budget.Memory, Bytes); }
    }

    // Half of the memory at once, so a file is large and the undo of the newest work stays in
    // memory. Objects that fill the memory cannot leave it: stop before the files become tiny.
    private void Spill()
    {
        long half = _budget.Memory / 2 / ChunkSize;
        int count = (int)Math.Min(Position / ChunkSize - SpilledChunks, Math.Max(1, half));
        if (_budget.Space is null || count < Math.Max(1, half / 4)) { return; }
        try { (_spill ??= new UndoSpill(_budget)).Write(_chunks, count); }
        catch (StorageTempException exception) { throw new TransactionUndoLimitException(Bytes + SpilledBytes, exception); }
        for (int i = 0; i < count; i++) { Return(_chunks[i]); }
        _chunks.RemoveRange(0, count);
    }

    private void AddChunk(int extra)
    {
        Reserve(extra + ChunkSize);
        _chunks.EnsureCapacity(_chunks.Count + 1);
        var chunk = _budget.Pool.Rent(ChunkSize);
        _chunks.Add(chunk);
        _capacity += chunk.Length;
        // A pool may lend a larger array than the one reserved.
        if (chunk.Length > ChunkSize) { Reserve(extra); }
    }

    // A truncation can end inside a spilled chunk. The next record continues in it.
    private void LoadTail(int extra)
    {
        AddChunk(extra);
        try { _spill!.TakeLast(_chunks[0]); }
        catch (StorageTempException exception) { throw new TransactionUndoLimitException(Bytes + SpilledBytes, exception); }
    }

    private static int ChunksFor(long length) => length == 0 ? 0 : checked((int)(1 + (length - 1) / ChunkSize));

    private void ReturnChunks(int keep)
    {
        while (_chunks.Count != 0 && SpilledChunks + _chunks.Count > keep)
        {
            var chunk = _chunks[^1];
            _chunks.RemoveAt(_chunks.Count - 1);
            Return(chunk);
        }
    }

    private void Return(byte[] chunk)
    {
        _capacity -= chunk.Length;
        _budget.Pool.Return(chunk, clearArray: true);
    }

    private byte[] Chunk(long offset)
    {
        int index = (int)(offset / ChunkSize) - SpilledChunks;
        return index < 0 ? _spill!.Read(index + SpilledChunks) : _chunks[index];
    }

    private byte ReadByte(long offset) => Chunk(offset)[offset % ChunkSize];

    private int ReadInt32(long offset)
    {
        Span<byte> encoded = stackalloc byte[sizeof(int)];
        Copy(offset, encoded);
        return BinaryPrimitives.ReadInt32LittleEndian(encoded);
    }

    private ulong ReadUInt64(long offset)
    {
        Span<byte> encoded = stackalloc byte[sizeof(ulong)];
        Copy(offset, encoded);
        return BinaryPrimitives.ReadUInt64LittleEndian(encoded);
    }

    private void Copy(long offset, Span<byte> target)
    {
        while (!target.IsEmpty)
        {
            int from = (int)(offset % ChunkSize);
            int size = Math.Min(target.Length, ChunkSize - from);
            Chunk(offset).AsSpan(from, size).CopyTo(target);
            target = target[size..];
            offset += size;
        }
    }

    private void Write(long offset, ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            int to = (int)(offset % ChunkSize);
            int size = Math.Min(source.Length, ChunkSize - to);
            source[..size].CopyTo(Chunk(offset).AsSpan(to));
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

    // A boundary between two entries, and the number of entries before it.
    internal readonly record struct Mark(long Position, long Count);

    // The positions of the first and the last entry that names the adapter.
    private record struct Adapter(long First, long Last, RecordVersionIndex Index);

    private sealed class DebugView
    {
        public DebugView(UndoLedger value) { _ = value; }
    }
}
