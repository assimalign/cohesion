using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Assimalign.Cohesion.Database.Documents.Internal;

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
    /// Copies names in ordinal order, from a name on or from the name after it.
    /// </summary>
    /// <returns>The number of names copied. It is below the length of the portion only at the end.</returns>
    public int CopyTo(Span<RecordHistory<TRecord>> portion, string from, bool including)
    {
        var (at, index) = Seek(from);
        if (!including && at < _blocks.Count && _blocks[at][index].Name == from) { index++; }
        int count = 0;
        for (; at < _blocks.Count && count < portion.Length; at++, index = 0)
        {
            var names = CollectionsMarshal.AsSpan(_blocks[at])[index..];
            names = names[..Math.Min(names.Length, portion.Length - count)];
            names.CopyTo(portion[count..]);
            count += names.Length;
        }
        return count;
    }

    // The block and the place in it of the first name that is not below the given one.
    private (int Block, int Index) Seek(string name)
    {
        int low = 0, high = _blocks.Count;
        // Most new names are above all others, and then the first comparison answers.
        for (int middle = high - 1; low < high; middle = (low + high) / 2)
        {
            if (string.CompareOrdinal(_blocks[middle][^1].Name, name) < 0) { low = middle + 1; }
            else { high = middle; }
        }
        if (low == _blocks.Count) { return (low, 0); }
        var block = _blocks[low];
        int first = 0, end = block.Count;
        while (first < end)
        {
            int middle = (first + end) / 2;
            if (string.CompareOrdinal(block[middle].Name, name) < 0) { first = middle + 1; }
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
