using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class BTreePruneQueue
{
    // The entries that a sweep may read for each one that it removes.
    private const long entriesPerDead = 10;
    private const int minimumCountedLimit = 64;

    private readonly Dictionary<(ulong OwnerId, string Name), Sweep> _sweeps = new();
    private readonly Queue<Sweep> _waitingSweeps = new();
    private Sweep? _runningSweep;
    private int _countedLimit = minimumCountedLimit;

    internal int CountedIndexes
    {
        get { lock (_sync) { return _sweeps.Count; } }
    }

    // Counts a dead entry of an index that has no leaves to queue. The entries are the live and
    // the dead ones that the index holds now.
    internal void AddDead(ulong ownerId, string name, ulong deleter, long entries)
    {
        lock (_sync)
        {
            if (!_sweeps.TryGetValue((ownerId, name), out var sweep))
            {
                sweep = new Sweep(ownerId, name);
                _sweeps.Add((ownerId, name), sweep);
            }
            sweep.Count(deleter, entries);
            if (sweep.IsWaiting || !sweep.IsWorthwhile) { return; }
            sweep.Request();
            _waitingSweeps.Enqueue(sweep);
            if (_entries.Count + _waitingSweeps.Count > 1) { return; }
        }

        Filled?.Invoke();
    }

    // A dropped index does not report itself. Its count goes once the counts have doubled.
    private void ForgetDroppedIndexes()
    {
        (ulong OwnerId, string Name)[] counted;
        lock (_sync)
        {
            if (_sweeps.Count < _countedLimit) { return; }
            counted = [.. _sweeps.Keys];
        }

        foreach (var index in counted)
        {
            if (FindStructure(index.OwnerId, index.Name) is null)
            {
                lock (_sync) { _sweeps.Remove(index); }
            }
        }
        lock (_sync) { _countedLimit = Math.Max(minimumCountedLimit, 2 * _sweeps.Count); }
    }

    private IndexStructure? FindStructure(ulong ownerId, string name)
        => _findManager(ownerId)?.Structures.Find(ownerId, name);

    // Takes the next steps of a waiting sweep, under the apply gate. False when none can go on.
    private bool ContinueSweep(TransactionSequence bound, ref int steps, ref bool busy, CancellationToken cancellationToken)
    {
        if (!TryTakeSweep(bound.Value, out var sweep)) { return false; }

        bool waits = false;
        ulong walkBound = 0;
        try
        {
            if (FindStructure(sweep.OwnerId, sweep.Name) is not { } structure)
            {
                lock (_sync) { _sweeps.Remove((sweep.OwnerId, sweep.Name)); }
                return true;
            }

            bool goesOn = true;
            for (int step = 0; step < structure.StepsPerHold && goesOn; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var walked = structure.Sweep(sweep.Place, bound, cancellationToken);
                steps++;
                if (!walked.IsCompleted) { continue; }
                // The purge pass can have begun the walk of a vector index with an older bound.
                // Its entries need another walk then.
                goesOn = walked.Bound <= sweep.Newest;
                walkBound = walked.Bound;
            }
            waits = goesOn;
        }
        catch (StorageTransactionException exception) when (exception.Code != StorageTransactionErrorCode.ForeignStorage)
        {
            // Another bracket holds one of the pages.
            waits = true;
            busy = true;
        }
        catch (OperationCanceledException)
        {
            waits = true;
            throw;
        }
        finally { ReturnSweep(sweep, waits, walkBound); }
        return true;
    }

    private bool TryTakeSweep(ulong bound, out Sweep sweep)
    {
        lock (_sync)
        {
            int left = _waitingSweeps.Count;
            while (left-- > 0)
            {
                sweep = _waitingSweeps.Dequeue();
                if (sweep.Newest < bound)
                {
                    _runningSweep = sweep;
                    return true;
                }
                _waitingSweeps.Enqueue(sweep);
            }
            sweep = null!;
            return false;
        }
    }

    private void ReturnSweep(Sweep sweep, bool waits, ulong walkBound)
    {
        lock (_sync)
        {
            _runningSweep = null;
            if (!waits)
            {
                sweep.End(walkBound);
                if (!sweep.IsWorthwhile) { return; }
                sweep.Request();
            }
            _waitingSweeps.Enqueue(sweep);
        }
    }

    // The dead entries of one index: those that a waiting sweep removes, and those since then.
    [DebuggerDisplay("{Name}: {_dead} dead of {_entries}")]
    private sealed class Sweep
    {
        private long _entries;
        private long _dead;
        private ulong _newestDead;

        internal Sweep(ulong ownerId, string name)
        {
            OwnerId = ownerId;
            Name = name;
        }

        internal ulong OwnerId { get; }
        internal string Name { get; }
        internal IndexSweepPlace Place { get; } = new();
        internal bool IsWaiting { get; private set; }

        // The newest deleter of the entries that the waiting sweep removes.
        internal ulong Newest { get; private set; }

        internal bool IsWorthwhile => _dead != 0 && _dead * entriesPerDead >= _entries;

        internal void Count(ulong deleter, long entries)
        {
            _dead++;
            _newestDead = Math.Max(_newestDead, deleter);
            _entries = entries;
        }

        internal void Request()
        {
            IsWaiting = true;
            Newest = _newestDead;
            _dead = 0;
            _newestDead = 0;
        }

        // The walk removed the entries that died since the request too, unless its bound was too low
        // for one of them. The bound is zero after a failure.
        internal void End(ulong walkBound)
        {
            IsWaiting = false;
            if (_newestDead >= walkBound) { return; }
            _dead = 0;
            _newestDead = 0;
        }
    }
}
