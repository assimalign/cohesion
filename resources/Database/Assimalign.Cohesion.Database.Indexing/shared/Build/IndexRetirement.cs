using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

// Deviates from the repo namespace-matches-assembly rule: Indexing retirement
// orchestration is compiled into each model. No instance crosses an assembly boundary.
namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal sealed class IndexRetirement
{
    internal const int PageBudget = 64;
    private const long pendingCommitByteLimit = 16L * 1024 * 1024;

    // A full pass admits the current prefix of the waiting queue. Keep unfinished trees
    // separate so a large pinned prefix is never scanned again to reach the next batch.
    // The ticket preserves FIFO order across the two queues, including after a failure.
    private readonly HashSet<ulong> _owners = new();
    private readonly Queue<(ulong Owner, long Ticket)> _waiting = new();
    private readonly Queue<(ulong Owner, long Ticket, long? Pages)> _unfinished = new();
    private long _ticket;
    private int _admitted;
    private volatile bool _hasWork;

    internal bool HasWork => _hasWork;

    // Only the apply gate holder takes a tree. Scheduling can run during a registry rebuild.
    internal int Checks => Math.Min(PageBudget, _admitted + _unfinished.Count);
    internal Action<ulong>? Started { get; set; }
    internal Action<ulong, long>? Completed { get; set; }
    internal Action<ulong, Exception>? Failed { get; set; }

    internal void Schedule(ulong owner)
    {
        lock (_owners)
        {
            if (_owners.Add(owner)) { _waiting.Enqueue((owner, ++_ticket)); }
        }
    }

    internal void StartRound()
    {
        lock (_owners)
        {
            _admitted = _waiting.Count;
            _hasWork = _admitted + _unfinished.Count > 0;
        }
    }

    internal (ulong Owner, long? Pages) Take()
    {
        lock (_owners)
        {
            if (_admitted > 0 && (_unfinished.Count == 0 || _waiting.Peek().Ticket < _unfinished.Peek().Ticket))
            {
                _admitted--;
                return (_waiting.Dequeue().Owner, null);
            }
            var tree = _unfinished.Dequeue();
            return (tree.Owner, tree.Pages);
        }
    }

    internal void Return(ulong owner, long? pages, bool finished, bool pinned)
    {
        lock (_owners)
        {
            if (finished) { _owners.Remove(owner); }
            else if (pinned) { _waiting.Enqueue((owner, ++_ticket)); }
            else { _unfinished.Enqueue((owner, ++_ticket, pages)); }
            _hasWork = _admitted + _unfinished.Count > 0;
        }
        if (finished && pages.HasValue) { Completed?.Invoke(owner, pages.Value); }
    }

    internal void ReportFailure(ulong owner, Exception error, CancellationToken token)
    {
        // The worker tracks persistent page contention and reports it separately.
        if (!token.IsCancellationRequested && error is not (OperationCanceledException or ObjectDisposedException
            or StorageOfflineException or StorageTransactionException { Code: not StorageTransactionErrorCode.ForeignStorage }))
        {
            Failed?.Invoke(owner, error);
        }
    }

    internal static void Continue(Storage.Storage storage, CancellationToken token, Action<CancellationToken> reclaim)
    {
        try
        {
            using (TransactionCheckpointInterlock.ForStorage(storage)
                .Enter("IndexReclamation", 0, token, waitForAdmission: false))
            {
                reclaim(token);
            }
        }
        catch (TransactionAdmissionCanceledException) when (!token.IsCancellationRequested) { return; }

        // The journal orders detachment, page release and registration deletion. A lost
        // suffix is repeatable on open. Wait only outside the gate and only at the limit.
        storage.ConfirmPendingCommits(pendingCommitByteLimit);
    }

    // Covers the size trigger and admission pause only. Callers must also check
    // their engine's pending checkpoint signal and interval before another batch.
    internal static bool MustYield(Storage.Storage storage)
        => storage.IsCheckpointDue(TimeSpan.MaxValue) ||
            TransactionCheckpointInterlock.ForStorage(storage).IsAdmissionPaused;

    internal bool TryRelease(Storage.Storage storage, ulong owner, int budget, CancellationToken token,
        ref long? pages, out int freed, Action<string>? mutation)
    {
        freed = 0;
        token.ThrowIfCancellationRequested();
        if (MustYield(storage)) { return false; }

        // Null distinguishes a tree we have only inspected from a first attempt
        // that failed before it could commit a single page.
        if (pages is null)
        {
            pages = 0;
            Started?.Invoke(owner);
        }
        freed = FreePages(storage, owner, budget, token, mutation, awaitDurability: false);
        pages += freed;
        return true;
    }

    // Open-time cleanup (Key-Value) waits for the commit before opening the database.
    internal static bool TryFreePages(Storage.Storage storage, ulong owner, int budget,
        CancellationToken token, out int freed)
    {
        freed = 0;
        token.ThrowIfCancellationRequested();
        if (MustYield(storage)) { return false; }
        freed = FreePages(storage, owner, budget, token, null, awaitDurability: true);
        return true;
    }

    private static int FreePages(Storage.Storage storage, ulong owner, int budget,
        CancellationToken token, Action<string>? mutation, bool awaitDurability)
    {
        using var bracket = storage.BeginTransaction("IndexReclamation", unchecked((long)owner));
        int freed = storage.FreeOwnerPages(bracket, owner, budget);
        mutation?.Invoke("reclaim-pages");
        token.ThrowIfCancellationRequested();
        bracket.Commit(awaitDurability);
        return freed;
    }
}
