using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Transactions;


namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Retires unreachable owner chains in bounded storage brackets.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlTableReclamation")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlTableReclamation.DebugView))]
internal sealed class SqlTableReclamation
{
    internal const int BatchSize = 32;
    private const int bracketsPerPass = 64;
    private readonly SqlDatabase _database;
    private readonly object _readersLock = new();
    private readonly object _runLock = new();
    private readonly object _allocationCountLock = new();
    private readonly Dictionary<long, int> _readers = new();
    private readonly Dictionary<ulong, Pending> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private long _epoch;
    private long _lastBracketEpoch = -1;
    private long _reclaimedPages;
    private int _discover = 1;
    private int _pendingCount;
    private int _running;
    private bool _closed;

    internal SqlTableReclamation(SqlDatabase database) { _database = database; }

    internal long ReclaimedPages => Interlocked.Read(ref _reclaimedPages);
    // Copy samples only inside its own apply brackets. Pair allocator releases
    // with their counter update so an in-flight commit cannot lose or invent
    // allocations. No page walk, storage mutation or coordinator gate is taken.
    internal long CaptureAllocationCount()
    {
        lock (_allocationCountLock)
        {
            var pages = _database.DataStorage.PageManager;
            return checked(pages.PageCount - pages.FreePageCount + _reclaimedPages);
        }
    }

    // Scheduling hint. Discovery can consume a request between reads, before
    // it publishes the pending count. Tests can pause the observer at that point.
    internal bool HasWork => SampleWork(null);

    internal bool SampleWork(Action? afterRunningRead)
    {
        if (Volatile.Read(ref _running) != 0) { return true; }
        afterRunningRead?.Invoke();
        return Volatile.Read(ref _discover) != 0 || Volatile.Read(ref _pendingCount) != 0;
    }

    internal Action<ulong, CancellationToken>? BeforeBatch { get; set; }
    internal Action<ulong, CancellationToken>? AfterAdmission { get; set; }
    internal Action<ulong, CancellationToken>? BeforeBatchCommit { get; set; }
    internal Action<ulong, int>? AfterBatch { get; set; }

    // Tests wait for an in-flight discovery pin to roll back and capture while
    // still excluding the next discovery. Waiting for HasWork alone leaves a
    // gap before enumeration and can wait forever behind a leaked builder.
    // Release the data gate, _writer and _sync first. Reclamation holds this
    // run lock while waiting for the data gate and later accesses the catalog.
    // The snapshot excludes reclamation pins, not other background/application work.
    internal IReadOnlyList<TransactionContext> CaptureOpenContextsForTesting(Action? waiting = null)
    {
        if (!Monitor.TryEnter(_runLock))
        {
            waiting?.Invoke();
            if (!Monitor.TryEnter(_runLock, TimeSpan.FromSeconds(30)))
            { throw new TimeoutException(ErrorMessages.ReclamationContextBarrierTimeout); }
        }
        try { return _database.Coordinator.GetOpenContexts(); }
        finally { Monitor.Exit(_runLock); }
    }

    internal void Request()
    {
        Volatile.Write(ref _discover, 1);
        _database.Engine.UndoDeferredSignal.Set();
    }

    // A transaction can be rolled back by another flow while its statement still reads.
    // This lease outlives that rollback, from before planning through materialization.
    internal long EnterStatement()
    {
        lock (_readersLock)
        {
            _readers.TryGetValue(_epoch, out int count);
            _readers[_epoch] = count + 1;
            return _epoch;
        }
    }

    internal void ExitStatement(long epoch)
    {
        lock (_readersLock)
        {
            if (--_readers[epoch] == 0) { _readers.Remove(epoch); }
        }
    }

    internal void RunBatch(CancellationToken cancellationToken)
    {
        lock (_runLock)
        {
            if (_closed || !_database.Engine.ProvisioningBuildComplete) { return; }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            CancellationToken token = linked.Token;
            token.ThrowIfCancellationRequested();
            Volatile.Write(ref _running, 1);
            try
            {
                if (Interlocked.Exchange(ref _discover, 0) != 0)
                {
                    try { Discover(token); }
                    catch { Volatile.Write(ref _discover, 1); throw; }
                }

                // Dictionary slots are reused as owners finish. Resume in discovery
                // order so newly discovered owners cannot jump ahead of waiting ones.
                var owners = _pending.Values.ToArray();
                Array.Sort(owners, static (left, right) => left.Epoch.CompareTo(right.Epoch));
                int start = 0;
                while (start < owners.Length && owners[start].Epoch <= _lastBracketEpoch) { ++start; }
                int brackets = 0;
                for (int i = 0; i < owners.Length && brackets < bracketsPerPass; ++i)
                {
                    token.ThrowIfCancellationRequested();
                    var pending = owners[(start + i) % owners.Length];
                    // A prepared TRUNCATE owner can become live atomically with removal of
                    // its intent, then later retire with a NEW intent for that same identity.
                    // Recheck the incarnation after the pins clear, before touching pages;
                    // an old prepared fence cannot protect readers of its later live owner.
                    if (!CanReclaim(pending)) { continue; }
                    if (!_database.Catalog.IsCurrentTableReclamation(pending.ObjectId, pending.Intent))
                    {
                        _pending.Remove(pending.ObjectId);
                        Volatile.Write(ref _pendingCount, _pending.Count);
                        Volatile.Write(ref _discover, 1);
                        continue;
                    }
                    if (!pending.Started)
                    {
                        pending.Started = true;
                        SqlDatabaseEventSource.Log.TableReclamationStarted(_database, pending.ObjectId);
                    }
                    BeforeBatch?.Invoke(pending.ObjectId, token);
                    token.ThrowIfCancellationRequested();
                    // One bracket can cross the threshold. Once it ends, no
                    // later owner or poll may keep a due checkpoint busy. The
                    // interval predicate also covers an already pending attempt
                    // after the worker has consumed its wake signal.
                    if (_database.Engine.CheckpointNeededSignal.IsSet ||
                        _database.DataStorage.IsCheckpointDue(_database.Engine.EngineOptions.CheckpointInterval))
                    {
                        SqlDatabaseEventSource.Log.TableReclamationYielded(_database, pending.ObjectId);
                        return;
                    }
                    if (pending.PagesDrained)
                    {
                        // The previous batch committed, but admission closed
                        // before we could remove the catalog intent. An empty
                        // bracket would cross a tiny trigger again on every
                        // retry. The fence and intent were rechecked above.
                        Complete(pending, token);
                        continue;
                    }
                    int reclaimed;
                    long commitLsn;
                    // Lock/latch order: reclamation run lock -> data checkpoint interlock ->
                    // allocation accounting -> storage transaction/page latches. No catalog,
                    // table or row lock is acquired or awaited inside this interlock.
                    // These identities can never acquire new writers or be reused by CREATE.
                    using (TransactionCheckpointInterlock.ForStorage(_database.DataStorage)
                        .EnterIndependent("SqlTableReclamation", unchecked((long)pending.ObjectId), token, waitForAdmission: false))
                    {
                        // Admission may have waited behind a writer that crossed the trigger.
                        // Disposal services a size-due checkpoint before the next admission.
                        AfterAdmission?.Invoke(pending.ObjectId, token);
                        if (_database.DataStorage.IsCheckpointDue(TimeSpan.MaxValue))
                        {
                            SqlDatabaseEventSource.Log.TableReclamationYielded(_database, pending.ObjectId);
                            return;
                        }
                        using var bracket = _database.DataStorage.BeginTransaction("SqlTableReclamation", unchecked((long)pending.ObjectId));
                        // Even a batch that rolls back gives the next owner its turn.
                        _lastBracketEpoch = pending.Epoch;
                        ++brackets;
                        reclaimed = _database.DataStorage.FreeOwnerPages(bracket, pending.ObjectId, BatchSize);
                        if (reclaimed < BatchSize)
                        { reclaimed += _database.DataStorage.FreeOwnerPages(bracket, SqlStorage.LargeValueOwner(pending.ObjectId), BatchSize - reclaimed); }
                        BeforeBatchCommit?.Invoke(pending.ObjectId, token);
                        token.ThrowIfCancellationRequested();
                        lock (_allocationCountLock)
                        {
                            bracket.Commit(awaitDurability: false);
                            commitLsn = _database.DataStorage.WriteAheadJournal.LastLsn;
                            Interlocked.Add(ref _reclaimedPages, reclaimed);
                        }
                    }
                    // Pace large owners outside the gate so successive batches
                    // leave other writers a turn. Short batches only keep the limit on
                    // unsynced journal bytes. Journal order protects the frees.
                    if (reclaimed == BatchSize) { _database.DataStorage.EnsureCommitDurable(commitLsn); }
                    else { _database.DataStorage.ConfirmPendingCommits(); }
                    // The crossing append can wake a checkpoint while this bracket is
                    // still active. Retry after it closes. Due persists until checkpoint,
                    // so the next bracket check yields: exactly one retry wake per cycle.
                    if (_database.DataStorage.IsCheckpointDue(_database.Engine.EngineOptions.CheckpointInterval))
                    { _database.Engine.CheckpointNeededSignal.Set(); }
                    SqlDatabaseEventSource.Log.PagesReclaimed(_database.Engine.Name, _database.DataStorage, pending.ObjectId, reclaimed);
                    pending.Pages += reclaimed;
                    AfterBatch?.Invoke(pending.ObjectId, reclaimed);

                    // A short batch alone does not prove the directory is empty: FreeOwnerPages
                    // skips stale snapshot entries (#1273), so completion checks the directory.
                    if (reclaimed < BatchSize && _database.DataStorage.GetOwnerPageCount(pending.ObjectId) == 0 &&
                        _database.DataStorage.GetOwnerPageCount(SqlStorage.LargeValueOwner(pending.ObjectId)) == 0 &&
                        _database.DataStorage.GetOwnerIndexPageCount(pending.ObjectId) == 0)
                    {
                        // The journal orders intent removal after the last batch. A crash
                        // between them leaves an empty owner directory to visit again.
                        pending.PagesDrained = true;
                        Complete(pending, token);
                    }
                }
            }
            catch (TransactionAdmissionCanceledException) when (!token.IsCancellationRequested) { /* Retry on the next maintenance pass. */ }
            finally { Volatile.Write(ref _running, 0); }
        }
    }

    private void Complete(Pending pending, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _database.Catalog.CompleteTableReclamationAsync(pending.ObjectId, pending.Intent, token).GetAwaiter().GetResult();
        _pending.Remove(pending.ObjectId);
        Volatile.Write(ref _pendingCount, _pending.Count);
        SqlDatabaseEventSource.Log.TableReclamationCompleted(_database, pending.ObjectId, pending.Pages);
    }

    private void Discover(CancellationToken cancellationToken)
    {
        // The catalog copies committed identities under its image monitor. Discovery
        // releases that monitor before fencing or data I/O.
        foreach (var (objectId, intent) in _database.Catalog.CaptureTableReclamations())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Prepared builds request discovery again when published or abandoned.
            // They must not keep the purge worker polling an unreclaimable fence.
            if (_database.Catalog.IsOwnerPrepared(objectId)) { continue; }
            if (_pending.TryGetValue(objectId, out var existing))
            {
                if (ReferenceEquals(existing.Intent, intent)) { continue; }
                _pending.Remove(objectId);
                Volatile.Write(ref _pendingCount, _pending.Count);
            }

            // Allocate the fence AFTER observing the committed unpublication, never
            // use the DROP transaction's earlier begin sequence. Every possible old
            // reader is at or below it, including snapshots begun during DROP or the
            // TRUNCATE visibility marker. The catalog hides retirement until that marker ends.
            var fence = _database.Coordinator.BeginSnapshotPinAsync(cancellationToken)
                .AsTask().GetAwaiter().GetResult();
            long epoch;
            try
            {
                lock (_readersLock) { epoch = _epoch++; }
            }
            finally
            {
                _database.Coordinator.RollbackAsync(fence, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            }
            _pending.Add(objectId, new Pending(objectId, intent, fence.Sequence, epoch));
            Volatile.Write(ref _pendingCount, _pending.Count);
        }
    }

    private bool CanReclaim(Pending pending)
    {
        // A durable abandonment intent also covers a tree still eligible for publication.
        // Its physical builder may have committed before the catalog publisher starts.
        if (_database.Catalog.IsOwnerPrepared(pending.ObjectId)) { return false; }
        if (_database.Coordinator.Manager.OldestActive <= pending.Fence
            || _database.Coordinator.GetOpenContexts().Any(context => context.Sequence <= pending.Fence))
        {
            return false;
        }
        lock (_readersLock) { return !_readers.Keys.Any(epoch => epoch <= pending.Epoch); }
    }

    internal void Stop()
    {
        _stop.Cancel();
        lock (_runLock) { _closed = true; }
    }

    [global::System.Diagnostics.DebuggerDisplay("Pending")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlTableReclamation.Pending.DebugView))]
    private sealed class Pending
    {
        internal Pending(ulong objectId, SqlReclamationIntent intent, TransactionSequence fence, long epoch)
        {
            ObjectId = objectId;
            Intent = intent;
            Fence = fence;
            Epoch = epoch;
        }
        internal ulong ObjectId { get; }
        internal SqlReclamationIntent Intent { get; }
        internal TransactionSequence Fence { get; }
        internal long Epoch { get; }
        internal bool Started { get; set; }
        internal bool PagesDrained { get; set; }
        internal long Pages { get; set; }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlTableReclamation.Pending value)
            {
                _ = value;
            }
        }
    }


    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlTableReclamation value)
        {
            _ = value;
        }
    }
}
