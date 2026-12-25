using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// The committed tombstones that wait for the prune bound, in commit order. The store's monitor
/// guards every member except <see cref="HasWork"/>.
/// </summary>
[DebuggerDisplay("{Count} versions, active round = {HasWork}")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PrunableVersions
{
    private const int chunkSize = 512;
    private readonly Queue<Chunk> _chunks = new();
    private Chunk? _tail;
    private volatile int _round;

    public int Count { get; private set; }

    /// <summary>
    /// Whether the current round still has versions that no batch has looked at.
    /// </summary>
    public bool HasWork => _round != 0;

    /// <summary>
    /// A round visits every version that waits now, once.
    /// </summary>
    internal void StartRound() => _round = Count;

    internal void Add(PrunableVersion version)
    {
        if (_tail is null || _tail.End == chunkSize)
        {
            _tail = new Chunk();
            _chunks.Enqueue(_tail);
        }

        _tail.Items[_tail.End++] = version;
        if (version.Deleter < _tail.Oldest) { _tail.Oldest = version.Deleter; }
        Count++;
    }

    /// <summary>
    /// Moves on to the next version below the bound. The others wait at the end for a later round.
    /// </summary>
    internal bool Seek(ulong bound)
    {
        while (_round > 0)
        {
            var head = _chunks.Peek();
            int waiting = head.End - head.Start;
            if (head.Oldest >= bound && waiting <= _round)
            {
                // Nothing in the whole chunk can go yet.
                _round -= waiting;
                if (_chunks.Count > 1)
                {
                    _chunks.Enqueue(_chunks.Dequeue());
                    _tail = head;
                }
                continue;
            }
            if (head.Items[head.Start].Deleter < bound) { return true; }
            Add(Next(head));
        }
        return false;
    }

    /// <summary>
    /// Takes the next versions below the bound out of the store.
    /// </summary>
    internal int Take(ulong bound, Span<PrunableVersion> batch)
    {
        int taken = 0;
        while (taken < batch.Length && Seek(bound)) { batch[taken++] = Next(_chunks.Peek()); }
        return taken;
    }

    private PrunableVersion Next(Chunk head)
    {
        var version = head.Items[head.Start++];
        _round--;
        Count--;
        if (head.Start == head.End)
        {
            _chunks.Dequeue();
            if (ReferenceEquals(head, _tail)) { _tail = null; }
        }
        return version;
    }

    // A consumed prefix may lower Oldest. It can only make Seek scan the rest
    // of this chunk, never skip a version eligible for removal.
    private sealed class Chunk
    {
        public readonly PrunableVersion[] Items = new PrunableVersion[chunkSize];
        public int Start;
        public int End;
        public ulong Oldest = ulong.MaxValue;
    }

    private sealed class DebugView
    {
        private readonly PrunableVersions _versions;

        public DebugView(PrunableVersions versions)
        {
            _versions = versions;
        }

        public int Count => _versions.Count;
        public bool HasWork => _versions.HasWork;
    }
}
