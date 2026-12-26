using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

using Separator = Assimalign.Cohesion.Database.Indexing.Internal.BTreeEntryOrder.Separator;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// The leaves of one database's B+Trees that deletes filled with dead entries, and the full-text
/// and vector indexes with many of them, so an engine's index-maintenance worker removes the
/// entries where they are instead of walking every index.
/// </summary>
/// <remarks>
/// <para>
/// A leaf waits under the owner and name of its index and the position of one of its entries.
/// Each visit looks the tree up and descends to that position from the root, under the apply
/// gate, so neither a dropped index nor a page that was freed and used again does any harm.
/// </para>
/// <para>
/// The queue lives in memory and holds at most 4,096 leaves. What it does not hold is found by
/// the bounded sweep of <see cref="BTreeIndexManager.PruneAsync"/>, and a visit looks at the leaf
/// to its right, so one leaf leads to the rest of a dead range.
/// </para>
/// <para>
/// A full-text or vector index waits as a whole, once about a tenth of its entries is dead. The
/// runs then take it from its first entry to its last in steps, in turns with the leaves.
/// </para>
/// </remarks>
[DebuggerDisplay("{Count} waiting")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed partial class BTreePruneQueue
{
    private const int capacity = 4096;
    private const int leavesPerHold = 16;
    private const int holdsPerRun = 16;
    private const long pendingCommitByteLimit = 16 * 1024 * 1024;

    private readonly Storage.Storage _storage;
    private readonly Func<TransactionSequence> _pruneBound;
    private readonly Func<ulong, BTreeIndexManager?> _findManager;
    private readonly object _sync = new();
    private readonly Queue<Entry> _entries = new();
    private readonly HashSet<long> _leaves = new();

    /// <summary>
    /// Creates the queue of one database.
    /// </summary>
    /// <param name="storage">The storage whose pages hold the trees.</param>
    /// <param name="pruneBound">The safe horizon below which no snapshot sees a deleted entry.</param>
    /// <param name="findManager">Finds the manager of the index with this owner; null when it was dropped.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static BTreePruneQueue Create(Storage.Storage storage, Func<TransactionSequence> pruneBound,
        Func<ulong, BTreeIndexManager?> findManager)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(pruneBound);
        ArgumentNullException.ThrowIfNull(findManager);

        return new BTreePruneQueue(storage, pruneBound, findManager);
    }

    private BTreePruneQueue(Storage.Storage storage, Func<TransactionSequence> pruneBound,
        Func<ulong, BTreeIndexManager?> findManager)
    {
        _storage = storage;
        _pruneBound = pruneBound;
        _findManager = findManager;
    }

    /// <summary>
    /// Gets or sets what runs when a leaf or an index enters the empty queue. It is called with
    /// the index latched, so it may set a signal and nothing else.
    /// </summary>
    public Action? Filled { get; set; }

    /// <summary>
    /// Gets a value indicating whether a waiting leaf or index can be pruned now.
    /// </summary>
    public bool HasWork
    {
        get
        {
            if (Count == 0) { return false; }

            // Writers need not commit in sequence order. An older range behind a
            // pinned leaf can be ready. Never ask the coordinator under the queue lock.
            ulong bound = _pruneBound().Value;
            lock (_sync)
            {
                foreach (var entry in _entries)
                {
                    if (entry.Newest < bound) { return true; }
                }
                foreach (var sweep in _waitingSweeps)
                {
                    if (sweep.Newest < bound) { return true; }
                }
                return false;
            }
        }
    }

    /// <summary>
    /// Gets the number of leaves and indexes that wait, including those a snapshot still reads
    /// and the index that a run is in.
    /// </summary>
    public int Count
    {
        get { lock (_sync) { return _entries.Count + _waitingSweeps.Count + (_runningSweep is null ? 0 : 1); } }
    }

    private int LeafCount
    {
        get { lock (_sync) { return _entries.Count; } }
    }

    internal bool Contains(long leafId)
    {
        lock (_sync) { return _leaves.Contains(leafId); }
    }

    internal void Add(ulong ownerId, string name, long leafId, Separator position, ulong newest, bool notify = true)
    {
        lock (_sync)
        {
            if (_entries.Count == capacity || !_leaves.Add(leafId)) { return; }
            _entries.Enqueue(new Entry(ownerId, name, leafId, position, newest));
            if (_entries.Count + _waitingSweeps.Count > 1) { return; }
        }

        if (notify) { Filled?.Invoke(); }
    }

    /// <summary>
    /// Prunes waiting leaves and indexes in short holds of the apply gate, and gives emptied pages
    /// back. Stops early when a checkpoint wants the gate or another writer holds a page.
    /// </summary>
    /// <param name="cancellationToken">Cancels between leaves and steps.</param>
    /// <returns>The number of leaves visited and of steps through full-text and vector indexes.</returns>
    /// <remarks>
    /// Commits do not wait for the disk. A crash can lose the last ones, and the pages then
    /// hold their dead entries again. A leaf or an index whose visit fails leaves the queue.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <exception cref="IndexCorruptionException">A tree page is damaged.</exception>
    public int Run(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Timed only while a listener takes the event (event-source.md, rule 9).
        bool timed = IndexEventSource.Log.IsEnabled(EventLevel.Verbose, IndexEventSource.Keywords.Pruning);
        long started = timed ? Stopwatch.GetTimestamp() : 0;
        int visited = 0;
        int steps = 0;
        long removed = 0;
        int freed = 0;
        bool busy = false;
        try
        {
            for (int hold = 0; hold < holdsPerRun && !busy && HasWork; hold++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (TransactionCheckpointInterlock.ForStorage(_storage).Enter("IndexPrune", 0, cancellationToken, waitForAdmission: false))
                {
                    var bound = _pruneBound();
                    if (hold == 0) { ForgetDroppedIndexes(); }
                    // Leaves and sweeps take turns, so neither waits until the other has ended.
                    if (hold % 2 != 0 && ContinueSweep(bound, ref steps, ref busy, cancellationToken)) { continue; }
                    int before = visited;
                    for (int leaf = 0; leaf < leavesPerHold && !busy; leaf++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!TryTake(bound.Value, out var entry)) { break; }
                        if (_findManager(entry.OwnerId)?.TryGetIndex(entry.OwnerId, entry.Name, out var tree) != true) { continue; }
                        try
                        {
                            var (entries, pages) = tree.PruneQueued(entry.Position, bound, cancellationToken);
                            visited++;
                            removed += entries;
                            freed += pages;
                        }
                        catch (StorageTransactionException exception) when (exception.Code != StorageTransactionErrorCode.ForeignStorage)
                        {
                            // Another bracket holds one of the pages, so the leaf waits for another
                            // turn. It is no news for the worker: calling Filled would spin it.
                            Return(entry);
                            busy = true;
                        }
                    }
                    if (visited == before && !busy) { ContinueSweep(bound, ref steps, ref busy, cancellationToken); }
                }

                _storage.ConfirmPendingCommits(pendingCommitByteLimit);
            }
        }
        catch (TransactionAdmissionCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A checkpoint wants the gate. The leaves keep their places.
        }

        if (timed && visited != 0) { IndexEventSource.Log.LeavesPruned(_storage, visited, removed, freed, LeafCount, started); }
        return visited + steps;
    }

    private bool TryTake(ulong bound, out Entry entry)
    {
        lock (_sync)
        {
            int left = _entries.Count;
            while (left-- > 0)
            {
                entry = _entries.Dequeue();
                if (entry.Newest < bound)
                {
                    _leaves.Remove(entry.LeafId);
                    return true;
                }
                _entries.Enqueue(entry);
            }
            entry = default;
            return false;
        }
    }

    private void Return(Entry entry)
    {
        lock (_sync)
        {
            if (_entries.Count < capacity && _leaves.Add(entry.LeafId)) { _entries.Enqueue(entry); }
        }
    }

    private readonly record struct Entry(ulong OwnerId, string Name, long LeafId, Separator Position, ulong Newest);

    private sealed class DebugView
    {
        private readonly BTreePruneQueue _queue;

        public DebugView(BTreePruneQueue queue)
        {
            _queue = queue;
        }

        public int Count => _queue.Count;
    }
}
