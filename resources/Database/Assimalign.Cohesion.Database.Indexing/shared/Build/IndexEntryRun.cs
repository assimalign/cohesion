using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

// Deviates from the repo namespace-matches-assembly rule: stateless Indexing build
// orchestration is compiled into each model; no instance crosses an assembly boundary.
namespace Assimalign.Cohesion.Database.Indexing.Internal;

/// <summary>
/// Collects index entries up to a memory limit, sorts them by key and inserts them in that order.
/// </summary>
/// <remarks>
/// Consecutive entries of a sorted run go to the same leaf, so a build whose keys arrive in random
/// order does not read and write a page for each entry. The entries hold no object of their own:
/// their keys and payloads lie one after the other in a single array.
/// </remarks>
[DebuggerDisplay("{_count} entries")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class IndexEntryRun : IDisposable
{
    private const int entryBytes = 32;
    private const int arrayBytes = 24;
    private const int firstEntries = 64;
    private const int firstBytes = 1024;
    private const int stampBytes = sizeof(uint) + sizeof(ulong);

    // One run stays short enough to sort without a look at the cancellation token.
    private const long longestRun = 128L * 1024 * 1024;

    private readonly long _limit;
    private readonly Func<long, bool> _fits;
    private readonly Action<long> _reserve;
    private readonly Action<long> _release;
    private Entry[] _entries = [];
    private byte[] _bytes = [];
    private int _count;
    private int _used;
    private bool _ordered = true;

    /// <param name="budget">The memory budget of the statement. The run takes up to half of it.</param>
    /// <param name="fits">Tells whether a number of bytes is left in the budget.</param>
    /// <param name="reserve">Reserves bytes, or throws the refusal of the statement.</param>
    /// <param name="release">Releases reserved bytes.</param>
    internal IndexEntryRun(long budget, Func<long, bool> fits, Action<long> reserve, Action<long> release)
    {
        _limit = Math.Min(budget / 2, longestRun);
        _fits = fits;
        _reserve = reserve;
        _release = release;
    }

    internal int Count => _count;

    internal bool HoldsMemory => _entries.Length != 0;

    /// <summary>
    /// Adds an entry, unless the run is full. An empty run takes every entry that the budget allows.
    /// </summary>
    internal bool TryAdd(IndexKey key, ulong reference, TransactionSequence writer, TransactionSequence deleter,
        ReadOnlyMemory<byte> payload, uint step = 0)
    {
        bool extended = step != 0 || deleter != TransactionSequence.None;
        int length = key.Length + payload.Length + (extended ? stampBytes : 0);
        // An empty run gives both arrays back for an entry that is longer than all of its bytes.
        if (_count == 0 && length > _bytes.Length) { Dispose(); }
        if (_count == _entries.Length && !TryGrow(ref _entries, _count, 1, entryBytes, firstEntries, MostEntries())) { return false; }
        if (length > _bytes.Length - _used
            && !TryGrow(ref _bytes, _used, length, 1, firstBytes, _limit - MostEntries() * entryBytes)) { return false; }

        int offset = _used;
        if (extended)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_bytes.AsSpan(offset), step);
            BinaryPrimitives.WriteUInt64LittleEndian(_bytes.AsSpan(offset + sizeof(uint)), deleter.Value);
            offset += stampBytes;
        }
        key.Encoded.CopyTo(_bytes.AsMemory(offset));
        payload.CopyTo(_bytes.AsMemory(offset + key.Length));
        var entry = new Entry(0, reference, writer, extended ? ~offset : offset, (short)key.Length, (short)payload.Length);
        if (_ordered && _count != 0)
        {
            ref readonly var last = ref _entries[_count - 1];
            int order = KeyFrom(last, 0).SequenceCompareTo(key.Encoded.Span);
            _ordered = order < 0 || (order == 0 && last.CompareVersion(entry, _bytes) <= 0);
        }
        _entries[_count++] = entry;
        _used += length;
        return true;
    }

    /// <summary>
    /// Sorts the run by key, entry reference, writer and step.
    /// </summary>
    internal void Sort()
    {
        if (!_ordered) { Sort(_entries.AsSpan(0, _count), 0); }
    }

    /// <summary>
    /// Sorts entries whose keys have the first bytes in common.
    /// </summary>
    /// <remarks>
    /// A pass skips the bytes that all of these keys share and sorts by the next eight as one number, so
    /// it reads each key once and compares entries without their keys. Entries that are still equal and
    /// have more bytes go to a pass of their own.
    /// </remarks>
    private void Sort(Span<Entry> entries, int start)
    {
        start += SharedBytes(entries, start);
        foreach (ref var entry in entries) { entry = entry with { Part = Part(KeyFrom(entry, start)) }; }
        int compared = start + sizeof(ulong);
        entries.Sort(new PartComparer(_bytes, compared));

        for (int first = 0, next; first < entries.Length; first = next)
        {
            next = first + 1;
            if (entries[first].KeyLength <= compared) { continue; }
            while (next < entries.Length && entries[next].Part == entries[first].Part) { next++; }
            if (next - first > 1) { Sort(entries[first..next], compared); }
        }
    }

    private int SharedBytes(ReadOnlySpan<Entry> entries, int start)
    {
        var shared = KeyFrom(entries[0], start);
        for (int i = 1; i < entries.Length && shared.Length != 0; i++)
        { shared = shared[..shared.CommonPrefixLength(KeyFrom(entries[i], start))]; }
        return shared.Length;
    }

    private ReadOnlySpan<byte> KeyFrom(in Entry entry, int start)
        => _bytes.AsSpan(entry.Offset + start, entry.KeyLength - start);

    /// <summary>
    /// Inserts the entry at a position of the run.
    /// </summary>
    internal ValueTask InsertAsync(BTreeIndex index, StorageTransaction bracket, int position, CancellationToken cancellationToken)
    {
        var entry = EntryAt(position);
        return index.InsertVersionAsync(bracket, entry.Key, entry.EntryReference, entry.Version.Writer, entry.Deleter,
            entry.Version.Step, entry.Payload, cancellationToken);
    }

    internal IEnumerable<BTreeBuildEntry> Entries()
    {
        for (int i = 0; i < _count; i++) { yield return EntryAt(i); }
    }

    private BTreeBuildEntry EntryAt(int position)
    {
        ref readonly var entry = ref _entries[position];
        int offset = entry.Offset;
        var deleter = entry.Extended
            ? new TransactionSequence(BinaryPrimitives.ReadUInt64LittleEndian(_bytes.AsSpan(offset - sizeof(ulong))))
            : TransactionSequence.None;
        return new(new IndexKey(_bytes.AsMemory(offset, entry.KeyLength)), entry.Reference,
            new(entry.Writer, entry.Step(_bytes)), deleter, _bytes.AsMemory(offset + entry.KeyLength, entry.PayloadLength));
    }

    /// <summary>
    /// Empties the run. It keeps its memory for the next entries, unless one of the arrays was half
    /// empty: longer or shorter keys then need another proportion.
    /// </summary>
    internal void Clear()
    {
        bool fitting = _count > _entries.Length / 2 && _used > _bytes.Length / 2;
        _count = 0;
        _used = 0;
        _ordered = true;
        if (!fitting) { Dispose(); }
    }

    public void Dispose()
    {
        _release(Cost(_entries.Length, entryBytes) + Cost(_bytes.Length, 1));
        _entries = [];
        _bytes = [];
        _count = 0;
        _used = 0;
        _ordered = true;
    }

    // The first eight bytes as a number. Zeros stand for the bytes that a shorter key does not have.
    private static ulong Part(ReadOnlySpan<byte> key)
    {
        if (key.Length >= sizeof(ulong)) { return BinaryPrimitives.ReadUInt64BigEndian(key); }
        ulong part = 0;
        for (int i = 0; i < key.Length; i++) { part |= (ulong)key[i] << (56 - 8 * i); }
        return part;
    }

    // The entries that fit in the limit together with their bytes, going by the entries so far.
    private long MostEntries() => _count == 0 ? _limit / 2 / entryBytes : _limit / (entryBytes + (_used + _count - 1) / _count);

    private bool TryGrow<T>(ref T[] array, int used, int more, int size, int first, long most)
    {
        long old = Cost(array.Length, size);
        long least = (long)used + more;
        long room = (_limit - Cost(_entries.Length, entryBytes) - Cost(_bytes.Length, 1)) / size;
        long capacity = Math.Max(first, Math.Min(Math.Min(2L * array.Length, most), array.Length + room));
        bool worthwhile = capacity >= least && capacity - array.Length >= array.Length / 8;
        if (_count != 0 && (!worthwhile || !_fits(Cost(capacity, size)))) { return false; }

        capacity = Math.Max(capacity, least);
        _reserve(Cost(capacity, size));
        var grown = GC.AllocateUninitializedArray<T>((int)capacity);
        Array.Copy(array, grown, used);
        array = grown;
        _release(old);
        return true;
    }

    private static long Cost(long capacity, int size) => capacity == 0 ? 0 : arrayBytes + capacity * size;

    // Keep the sortable record at 32 bytes. A complemented offset marks an extra
    // step and deleter immediately before the key. Live step-zero entries need neither.
    private readonly record struct Entry(ulong Part, ulong Reference, TransactionSequence Writer,
        int EncodedOffset, short KeyLength, short PayloadLength)
    {
        internal bool Extended => EncodedOffset < 0;
        internal int Offset => Extended ? ~EncodedOffset : EncodedOffset;
        internal uint Step(byte[] bytes)
            => Extended ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(Offset - stampBytes)) : 0;
        internal int CompareVersion(in Entry other, byte[] bytes)
        {
            int order = Reference.CompareTo(other.Reference);
            if (order != 0) { return order; }
            order = Writer.Value.CompareTo(other.Writer.Value);
            return order != 0 ? order : Step(bytes).CompareTo(other.Step(bytes));
        }
    }

    private readonly struct PartComparer : IComparer<Entry>
    {
        private readonly byte[] _bytes;
        private readonly int _compared;

        internal PartComparer(byte[] bytes, int compared)
        {
            _bytes = bytes;
            _compared = compared;
        }

        public int Compare(Entry left, Entry right)
        {
            int order = left.Part.CompareTo(right.Part);
            if (order != 0) { return order; }
            // Two keys with more bytes stay equal for now. A key that ends here comes before a longer one.
            if (left.KeyLength > _compared && right.KeyLength > _compared) { return 0; }
            order = left.KeyLength.CompareTo(right.KeyLength);
            return order != 0 ? order : left.CompareVersion(right, _bytes);
        }
    }

    private sealed class DebugView
    {
        private readonly IndexEntryRun _target;

        public DebugView(IndexEntryRun value)
        {
            _target = value;
        }

        public int Count => _target._count;
        public int Bytes => _target._used;
    }
}
