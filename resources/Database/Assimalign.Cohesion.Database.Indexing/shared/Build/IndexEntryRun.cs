using System;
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
        ReadOnlyMemory<byte> payload)
    {
        int length = key.Length + payload.Length;
        // An empty run gives both arrays back for an entry that is longer than all of its bytes.
        if (_count == 0 && length > _bytes.Length) { Dispose(); }
        if (_count == _entries.Length && !TryGrow(ref _entries, _count, 1, entryBytes, firstEntries, MostEntries())) { return false; }
        if (length > _bytes.Length - _used
            && !TryGrow(ref _bytes, _used, length, 1, firstBytes, _limit - MostEntries() * entryBytes)) { return false; }

        if (_ordered && _count != 0 && key.Encoded.Span.SequenceCompareTo(Key(_entries[_count - 1]).Span) < 0)
        {
            _ordered = false;
        }
        key.Encoded.CopyTo(_bytes.AsMemory(_used));
        payload.CopyTo(_bytes.AsMemory(_used + key.Length));
        _entries[_count++] = new(reference, writer, deleter, _used, (short)key.Length, (short)payload.Length);
        _used += length;
        return true;
    }

    /// <summary>
    /// Sorts the run by key, entry reference and writer.
    /// </summary>
    internal void Sort()
    {
        if (!_ordered) { _entries.AsSpan(0, _count).Sort(new EntryComparer(_bytes)); }
    }

    /// <summary>
    /// Inserts the entry at a position of the run.
    /// </summary>
    internal ValueTask InsertAsync(BTreeIndex index, StorageTransaction bracket, int position, CancellationToken cancellationToken)
    {
        var entry = _entries[position];
        return index.InsertVersionAsync(bracket, new IndexKey(Key(entry)), entry.Reference, entry.Writer, entry.Deleter,
            _bytes.AsMemory(entry.Offset + entry.KeyLength, entry.PayloadLength), cancellationToken);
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
    }

    private ReadOnlyMemory<byte> Key(Entry entry) => _bytes.AsMemory(entry.Offset, entry.KeyLength);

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

    private readonly record struct Entry(ulong Reference, TransactionSequence Writer, TransactionSequence Deleter,
        int Offset, short KeyLength, short PayloadLength);

    private readonly struct EntryComparer : IComparer<Entry>
    {
        private readonly byte[] _bytes;

        internal EntryComparer(byte[] bytes)
        {
            _bytes = bytes;
        }

        public int Compare(Entry left, Entry right)
        {
            int order = _bytes.AsSpan(left.Offset, left.KeyLength).SequenceCompareTo(_bytes.AsSpan(right.Offset, right.KeyLength));
            if (order != 0) { return order; }
            order = left.Reference.CompareTo(right.Reference);
            return order != 0 ? order : left.Writer.Value.CompareTo(right.Writer.Value);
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
