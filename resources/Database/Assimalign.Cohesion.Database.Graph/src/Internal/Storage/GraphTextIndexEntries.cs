using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Collects the entries of a new text index: every distinct trigram with the nodes that hold it.
/// </summary>
/// <remarks>
/// The nodes arrive in ascending order, so each trigram's list is in order without a sort, and a
/// trigram's last node tells whether the current value already counted. A trigram of one node takes no block.
/// </remarks>
[DebuggerDisplay("{_trigrams.Count} trigrams of {_nodes.Count} nodes")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class GraphTextIndexEntries
{
    // A block links to the next one and holds seven node positions.
    private const int blockLength = 8;
    private const int segmentShift = 12;
    private const int segmentLength = 1 << segmentShift;
    private const int trigramBytes = 44;
    private const int nodeBytes = 24;

    private readonly Dictionary<ulong, NodeList> _trigrams = [];
    private readonly List<(ulong Id, ulong Location, TransactionSequence Writer)> _nodes = [];
    private readonly List<int[]> _segments = [];
    private readonly Action<long>? _reserve;
    private int _used;

    internal GraphTextIndexEntries(Action<long>? reserve)
    {
        _reserve = reserve;
    }

    /// <summary>
    /// Adds the trigrams of a node's value. A node's id is greater than the id before it.
    /// </summary>
    internal void Add(string text, ulong id, ulong location, TransactionSequence writer, CancellationToken cancellationToken)
    {
        if (_nodes.Count == _nodes.Capacity)
        {
            int capacity = Math.Max(64, checked(_nodes.Capacity * 2));
            _reserve?.Invoke(24 + (long)capacity * nodeBytes);
            _nodes.Capacity = capacity;
        }
        int node = _nodes.Count;
        _nodes.Add((id, location, writer));

        ulong trigram = 0;
        int count = 0;
        foreach (var scalar in text.EnumerateRunes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            trigram = GraphTextTrigrams.Append(trigram, scalar);
            if (++count >= 3) { Add(trigram, node); }
        }
    }

    /// <summary>
    /// Sorts the trigrams and returns the index entries in key order. The entries share the memory of one key.
    /// </summary>
    internal IEnumerable<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> Read()
    {
        _reserve?.Invoke(24 + 8L * _trigrams.Count);
        var trigrams = new ulong[_trigrams.Count];
        _trigrams.Keys.CopyTo(trigrams, 0);
        Array.Sort(trigrams);
        return Enumerate(trigrams);
    }

    private IEnumerable<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> Enumerate(ulong[] trigrams)
    {
        var bytes = new byte[GraphTextTrigrams.KeyLength + sizeof(ulong)];
        var key = new IndexKey(bytes);
        foreach (ulong trigram in trigrams)
        {
            GraphTextTrigrams.WriteKey(bytes, trigram);
            var nodes = _trigrams[trigram];
            int node = nodes.First;
            int slot = nodes.FirstBlock + 1;
            for (int index = 0; index < nodes.Count; index++)
            {
                if (index != 0)
                {
                    node = Slot(slot++);
                    if (slot % blockLength == 0) { slot = Slot(slot - blockLength) + 1; }
                }
                var (id, location, writer) = _nodes[node];
                BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(GraphTextTrigrams.KeyLength), id);
                yield return (key, location, writer);
            }
        }
    }

    private void Add(ulong trigram, int node)
    {
        if (_trigrams.Count == _trigrams.Capacity)
        {
            int capacity = Math.Max(256, checked(_trigrams.Capacity * 2));
            _reserve?.Invoke(48 + (long)capacity * trigramBytes);
            // The table rounds its size up to a prime.
            int rounded = _trigrams.EnsureCapacity(capacity);
            _reserve?.Invoke((long)(rounded - capacity) * trigramBytes);
        }
        ref var nodes = ref CollectionsMarshal.GetValueRefOrAddDefault(_trigrams, trigram, out bool exists);
        if (!exists)
        {
            nodes.First = node;
        }
        else
        {
            if (nodes.Last == node) { return; }
            int position = (nodes.Count - 1) % (blockLength - 1);
            if (position == 0) { StartBlock(ref nodes); }
            Slot(nodes.LastBlock + 1 + position) = node;
        }
        nodes.Last = node;
        nodes.Count++;
    }

    private void StartBlock(ref NodeList nodes)
    {
        if (_used == _segments.Count << segmentShift)
        {
            // The segment, and its share of the list that holds the segments.
            _reserve?.Invoke(24 + 4L * segmentLength + 32);
            _segments.Add(new int[segmentLength]);
        }
        if (nodes.Count == 1) { nodes.FirstBlock = _used; }
        else { Slot(nodes.LastBlock) = _used; }
        nodes.LastBlock = _used;
        _used = checked(_used + blockLength);
    }

    private ref int Slot(int position) => ref _segments[position >> segmentShift][position & (segmentLength - 1)];

    // Positions in the node list and in the blocks.
    private struct NodeList
    {
        internal int First;
        internal int Last;
        internal int Count;
        internal int FirstBlock;
        internal int LastBlock;
    }

    private sealed class DebugView
    {
        private readonly GraphTextIndexEntries _target;

        public DebugView(GraphTextIndexEntries value)
        {
            _target = value;
        }

        public int Trigrams => _target._trigrams.Count;
        public int Nodes => _target._nodes.Count;
    }
}
