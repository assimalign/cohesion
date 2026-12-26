using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

// Deviates from the repo RootNamespace rule per design decision: the version directory of a catalog
// is compiled into each model. No instance crosses an assembly boundary.
namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// The names under one parent with their histories, in a table for lookups and in ordinal order.
/// </summary>
/// <remarks>
/// <see cref="Find"/> and <see cref="Count"/> take no lock. All other members need the lock of the
/// directory. The order is kept in blocks, so that a new name moves a part of one block and not the
/// rest of all names.
/// </remarks>
/// <typeparam name="TRecord">The content of a version.</typeparam>
[DebuggerDisplay("Count = {Count}")]
[DebuggerTypeProxy(typeof(RecordNames<>.DebugView))]
internal sealed class RecordNames<TRecord>
{
    private const int blockSize = 256;

    // The blocks of a larger range are not counted one after the other.
    private const int countedBlocks = 16;

    private readonly ConcurrentDictionary<string, RecordHistory<TRecord>> _table = new(concurrencyLevel: 1, capacity: 16, StringComparer.Ordinal);

    // No block is empty, and every name of a block is above the names of the blocks before it.
    private readonly List<List<RecordHistory<TRecord>>> _blocks = [];

    public int Count
    {
        get => Volatile.Read(ref field);
        private set => Volatile.Write(ref field, value);
    }

    /// <summary>
    /// Finds the history of a name.
    /// </summary>
    public RecordHistory<TRecord>? Find(string name) => _table.TryGetValue(name, out var history) ? history : null;

    /// <summary>
    /// Adds a name that is not there yet.
    /// </summary>
    public void Add(RecordHistory<TRecord> history)
    {
        var (at, index) = Seek(history.Name);
        if (at == _blocks.Count)
        {
            // Above all other names. Ids that grow with time arrive here and fill block after block.
            if (at == 0 || _blocks[^1].Count == blockSize) { _blocks.Add([]); }
            _blocks[^1].Add(history);
        }
        else
        {
            var block = _blocks[at];
            if (block.Count == blockSize)
            {
                const int half = blockSize / 2;
                var upper = block.GetRange(half, half);
                block.RemoveRange(half, half);
                _blocks.Insert(at + 1, upper);
                if (index > half) { (block, index) = (upper, index - half); }
            }
            block.Insert(index, history);
        }
        _table[history.Name] = history;
        Count++;
    }

    /// <summary>
    /// Removes a name that is there.
    /// </summary>
    public void Remove(RecordHistory<TRecord> history)
    {
        _table.TryRemove(history.Name, out _);
        var (at, index) = Seek(history.Name);
        _blocks[at].RemoveAt(index);
        Count--;
        if (_blocks[at].Count == 0) { _blocks.RemoveAt(at); return; }

        // Join two neighbors that have become small, so that the blocks stay as few as the names need.
        int left = at + 1 < _blocks.Count ? at : at - 1;
        if (left < 0 || _blocks[left].Count + _blocks[left + 1].Count > blockSize / 2) { return; }
        _blocks[left].AddRange(_blocks[left + 1]);
        _blocks.RemoveAt(left + 1);
    }

    /// <summary>
    /// Copies the first names of a range in ordinal order, or its last names in the reverse order.
    /// Without a range these are the first or the last of all names.
    /// </summary>
    /// <returns>The number of names copied. It is below the length of the portion only at the end.</returns>
    public int CopyTo(Span<RecordHistory<TRecord>> portion, RecordNameRange? range, bool descending)
    {
        var (start, end) = Seek(range);
        int count = 0;
        for (int i = start.Block; i <= end.Block && count < portion.Length; i++)
        {
            int at = descending ? end.Block - (i - start.Block) : i;
            int first = at == start.Block ? start.Index : 0;
            int last = at == end.Block ? end.Index : _blocks[at].Count;
            int taken = Math.Min(last - first, portion.Length - count);
            if (taken <= 0) { continue; }
            var names = portion.Slice(count, taken);
            CollectionsMarshal.AsSpan(_blocks[at]).Slice(descending ? last - taken : first, taken).CopyTo(names);
            if (descending) { names.Reverse(); }
            count += taken;
        }
        return count;
    }

    /// <summary>
    /// Counts the names of a range. Over many blocks the count comes from their average length and is
    /// not exact.
    /// </summary>
    public (int Count, bool IsExact) GetCount(RecordNameRange range)
    {
        var (start, end) = Seek(range);
        int blocks = end.Block - start.Block;
        if (blocks < 0) { return (0, true); }
        int count = end.Index - start.Index;
        if (blocks > countedBlocks) { return (count + (int)((long)blocks * Count / _blocks.Count), false); }
        for (int at = start.Block; at < end.Block; at++) { count += _blocks[at].Count; }
        return (Math.Max(count, 0), true);
    }

    // The place of the first name of a range, and that of the first name after the range.
    private ((int Block, int Index) Start, (int Block, int Index) End) Seek(RecordNameRange? range)
        => (range?.Lower is { } lower ? Seek(lower, above: !range.IncludesLower) : (0, 0),
            range?.Upper is { } upper ? Seek(upper, above: range.IncludesUpper) : (_blocks.Count, 0));

    // The block and the place in it of the first name that is not below the given one, or that is above it.
    private (int Block, int Index) Seek(string name, bool above = false)
    {
        // A name before that place compares below the limit.
        int limit = above ? 1 : 0;
        int low = 0, high = _blocks.Count;
        // Most new names are above all others, and then the first comparison answers.
        for (int middle = high - 1; low < high; middle = (low + high) / 2)
        {
            if (string.CompareOrdinal(_blocks[middle][^1].Name, name) < limit) { low = middle + 1; }
            else { high = middle; }
        }
        if (low == _blocks.Count) { return (low, 0); }
        var block = _blocks[low];
        int first = 0, end = block.Count;
        while (first < end)
        {
            int middle = (first + end) / 2;
            if (string.CompareOrdinal(block[middle].Name, name) < limit) { first = middle + 1; }
            else { end = middle; }
        }
        return (low, first);
    }

    private sealed class DebugView
    {
        private readonly RecordNames<TRecord> _target;

        public DebugView(RecordNames<TRecord> value)
        {
            _target = value;
        }

        public int Count => _target.Count;
    }
}
