using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Transactions;

/// <summary>
/// Grants and releases hierarchical locks for write-write conflict control: a lock table keyed
/// by <see cref="LockResource"/> with a mode-compatibility matrix, a FIFO queue per resource,
/// and wait-for-graph detection that repairs soft queue cycles before choosing a hard-cycle victim.
/// </summary>
/// <remarks>
/// <para>
/// MVCC keeps readers lock-free; the lock manager arbitrates writers. Locks are owned by
/// transaction sequences and are released as a set at commit or rollback. Before applying any
/// writes, a statement may use <see cref="MarkStatement"/> and <see cref="ReleaseSince"/> to
/// release only its new resources and retry arbitration. A request whose wait
/// would close an unavoidable held-lock cycle is chosen as the victim and fails with
/// <see cref="TransactionDeadlockException"/>.
/// </para>
/// <para>
/// <b>Grants (#1390).</b> An owner keeps every mode it was granted on a resource, and a request
/// is granted when no other owner holds a mode it conflicts with and no request of another owner
/// queued ahead of it conflicts with it, so a stream of compatible grants cannot pass a waiting
/// request for as long as the stream lasts. A request that waits joins the end of the queue,
/// except that one of an owner already holding the resource goes ahead of the first queued
/// request that waits for that owner, which is what grants a re-grant at once. A release, and a
/// request that leaves the queue without a grant, wake the requests queued on the resource in
/// FIFO order. This is PostgreSQL's lock manager.
/// </para>
/// <para>
/// <b>Deadlock detection (#1390).</b> The wait-for graph is read from the table each time a
/// request queues: the requester waits for every owner holding a mode its request conflicts
/// with, and for the owner of every conflicting request queued ahead of it; the search follows
/// each of those owners' own queued requests the same way. A cycle first tries queue
/// reordering; a hard held-lock cycle makes the requester the victim. A grant can add an edge too, from a request queued on the resource to the
/// owner granted it, but with the queue's places that request already waits for the owner, so
/// no grant closes a cycle; a grant to an owner with a request queued still searches from it,
/// and a request found on a cycle would fail as the victim. Every wait-for edge between
/// transactions is a lock of this table: the coordinator's apply gate, the storage's page
/// latches and its page write locks are never held across a wait here (a request that would
/// wait inside a statement apply is refused; see <see cref="AcquireAsync"/>).
/// </para>
/// <para>
/// <b>The coordinator's engine mode (#1226, #1268).</b> A <see cref="TransactionCoordinator"/>
/// hands its engine the same lock manager its <see cref="TransactionManager"/> uses, in an
/// internal mode it installs once. In that mode <see cref="ReleaseAll"/> releases nothing for a
/// transaction the manager still tracks: the manager releases that transaction's locks itself,
/// through an internal unfiltered release, when the transaction leaves its active table. That is
/// what keeps a rolled-back writer whose undo is deferred holding its locks. A wait in that mode
/// also ends when the database's storage goes offline. A lock manager from <see cref="Create"/>
/// has no such mode and behaves as a plain lock table. The mode replaced a private decorator,
/// which a sealed type cannot have (plan §6.2).
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("LockManager")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.LockManager.DebugView))]
public sealed class LockManager
{
    private static readonly string _errorLockManagerFailEndedFailure = ErrorMessages.LockManagerFailEndedFailure;

    private static readonly string _errorLockManagerAcquireCoreAsyncFailure = ErrorMessages.LockManagerAcquireCoreAsyncFailure;

    private static readonly string _errorLockManagerAbandonedFailure = ErrorMessages.LockManagerAbandonedFailure;

    // Compatibility matrix indexed [held, requested]:
    // Shared, Update, Exclusive, IntentShared, IntentExclusive. It is symmetric.
    private static readonly bool[,] _compatible =
    {
        //               S      U      X      IS     IX
        /* S  */ { true,  true,  false, true,  false },
        /* U  */ { true,  false, false, true,  false },
        /* X  */ { false, false, false, false, false },
        /* IS */ { true,  true,  false, true,  true  },
        /* IX */ { false, false, false, true,  true  },
    };

    private const int modeCount = 5;
    private const byte allModes = (1 << modeCount) - 1;

    // The modes each mode conflicts with, as a mask with bit (int)mode set for each: a row of the
    // matrix. The matrix is symmetric, so a row is also the held modes a request for the mode
    // conflicts with.
    private static readonly byte[] _conflicts = BuildConflicts();

    // For each mask of modes an owner holds, the requested modes it conflicts with: the union of
    // its modes' rows.
    private static readonly byte[] _heldConflicts = BuildHeldConflicts();

    // The table is split by resource and the owners by sequence, so that clients on unrelated
    // resources do not meet. Lock order: resource partitions in ascending order, then
    // _waitingSync, then one owner partition. A request granted at once holds its resource's
    // partition and, inside it, its owner's. An end closes its owner under the owner's partition
    // alone, visits its entries and wakes their queues one partition at a time, and then drops
    // the owner. Whatever queues, reorders, cancels or searches, rolls back to a savepoint, or
    // ends an owner with a request under way holds every resource partition (HoldAll) and so sees
    // and changes the whole table at one moment, as PostgreSQL's detector does
    // (src/backend/storage/lmgr/proc.c:1880-1891).
    private const int partitionBits = 4;
    private readonly ResourcePartition[] _resources = CreatePartitions<ResourcePartition>();
    private readonly OwnerPartition[] _owners = CreatePartitions<OwnerPartition>();

    // The entries and the places of the table, used or free.
    internal (int Entries, int Places) TableSize
    {
        get
        {
            int entries = 0;
            int places = 0;

            foreach (var partition in _resources)
            {
                lock (partition.Sync)
                {
                    entries += partition.Count;
                    places += partition.Places;
                }
            }

            return (entries, places);
        }
    }

    internal (int Writers, int Grants)? ScopeGrantCounts
    {
        get
        {
            int writers = 0;
            int grants = 0;

            foreach (var partition in _owners)
            {
                lock (partition.Sync)
                {
                    foreach (var owner in partition.Owners.Values)
                    {
                        if (owner.Changes is { } changes)
                        {
                            writers++;
                            grants += changes.Count;
                        }
                    }
                }
            }

            return writers == 0 ? null : (writers, grants);
        }
    }

    // What the table lists now, for a test that a release left nothing behind.
    internal (int Resources, int Owners, int Grants, int Queued, int WaitingOwners) TableCounts
    {
        get
        {
            using (HoldAll())
            {
                int resources = 0;
                int owners = 0;
                int grants = 0;
                int queued = 0;

                foreach (var partition in _resources)
                {
                    resources += partition.Count;
                }

                foreach (var partition in _owners)
                {
                    lock (partition.Sync)
                    {
                        owners += partition.Owners.Count;

                        foreach (var owner in partition.Owners.Values)
                        {
                            grants += owner.Grants.Count;
                            queued += owner.Pending;
                        }
                    }
                }

                return (resources, owners, grants, queued, _waiting.Count);
            }
        }
    }

    // The requests each owner has queued and not yet had granted, failed or canceled. The deadlock
    // detector reads an owner's wait-for edges from these, the grants of their entries and the
    // requests queued ahead of them, as the table stands when it looks, never from a graph recorded
    // when the request queued (#1390): the owners a waiter waits for change while it waits. A
    // release grants the resource to a request queued ahead of it; a holder is granted a stronger
    // mode past it; a holder it first waited for releases. Edges recorded at the request named
    // holders that had left and missed every later one, so two transactions could wait for each
    // other with neither edge in the graph, until a cancellation ended one wait. PostgreSQL's
    // detector likewise reads its edges from the lock table each time it runs, under every
    // partition lock (CheckDeadLock, src/backend/storage/lmgr/proc.c:1880-1891): a hard edge to
    // each holder of a conflicting mode, a soft edge to each waiter queued ahead with a conflicting
    // request (FindLockCycleRecurseMember, src/backend/storage/lmgr/deadlock.c:561-583, :624-768).
    // Read and written with every resource partition held, or with one of them and _waitingSync:
    // a release that wakes the queue of one entry (TryWakeLocked).
    private readonly Dictionary<ulong, List<Waiter>> _waiting = new();
    private readonly Lock _waitingSync = new();

    // The cycle search's working sets, reused with every partition held so a search allocates nothing.
    private readonly HashSet<ulong> _searchVisited = new();
    private readonly Stack<ulong> _searchFrontier = new();

    // The entries whose queues must be walked again before the partitions are released, because a
    // request queued there may have become grantable: a holder left, a request left the queue
    // without a grant, or an owner with a request queued there became a holder
    // (WakeScheduledLocked). Reused with every partition held, and empty whenever one is free.
    private readonly List<LockEntry> _wake = new();

    // The coordinator's engine mode, null for a standalone lock manager: whether the transaction
    // manager still owes an owner's release (ReleaseAll then leaves it to the manager), and the
    // source canceled, with its cause kept beside it, once the storage went offline (Abandon).
    private Func<ulong, bool>? _releaseOwedByManager;
    private CancellationTokenSource? _abandon;
    private readonly AsyncLocal<TimeSpan> _lockTimeout = new();
    private StorageOfflineException? _abandonCause;

    // The storage name the coordinator hands over with the engine mode, for the event source's
    // database payload; empty for a standalone lock manager.
    private string _database = string.Empty;

    // True for the flow of a statement apply that holds the coordinator's apply gate, null for a
    // standalone lock manager: a request that would wait there is refused (WaitInsideApply).
    private Func<bool>? _insideApply;

    // The requests that look for their grant right now and do not sleep yet (LookForGrant). A look that finds its
    // grant adds one to the credit and a look in vain takes one. Without credit one request of sixteen looks, and
    // each look in vain then doubles that number, up to its limit. The first look that finds its grant gives the
    // whole credit back. _unlooked counts those that did not look.
    private int _looking;
    private int _lookCredit = maxLookCredit;
    private int _lookEvery = minLookEvery;
    private int _unlooked;
    private const int maxLookCredit = 8;
    private const int minLookEvery = 16;
    private const int maxLookEvery = 64;

    // How a lock request's wait ended, as the LockWaitStop event names it.
    private const string waitGranted = "Granted";
    private const string waitCancelled = "Cancelled";
    private const string waitTimedOut = "Timeout";
    private const string waitEnded = "Ended";
    private const string waitAbandoned = "Abandoned";
    private const string waitDeadlock = "Deadlock";

    // The most blockers a LockWaitBlocked report names for the waiting request, for each blocker
    // it describes in turn, and the most queued requests it lists for a blocker. The report is
    // built with the table held, and ETW drops an event larger than 64 KB, so it is bounded; the rest is
    // counted ("... (+N more)").
    private const int maxBlockersDescribed = 16;
    private const int maxNestedBlockersDescribed = 4;
    private const int maxQueuedDescribed = 4;

    /// <summary>Initializes a standalone FIFO lock table with deadlock detection.</summary>
    public LockManager()
    {
    }

    // Per-manager test seams; all run outside the partitions.
    internal Action<CancellationTokenSource>? WaitTimerArmed { get; set; }
    internal Action? BeforeWaitOutcome { get; set; }
    internal Action? BeforeGrantNotification { get; set; }

    // How long the first request of a queue looks for its grant before it sleeps. The second one waits for two
    // transactions and looks twice as long. MaxLooking is how many requests look at a time, and how many places from
    // the front of its queue a request may stand for it: none with one core. A test sets them.
    internal TimeSpan LookTime { get; set; } = TimeSpan.FromMicroseconds(150);
    internal int MaxLooking { get; set; } = Math.Min(2, Environment.ProcessorCount / 2);
    internal int LookingCount => Volatile.Read(ref _looking);

    /// <summary>
    /// Acquires a lock on the specified resource for the specified transaction,
    /// waiting until the lock is granted, the wait times out, or a deadlock is resolved.
    /// </summary>
    /// <param name="owner">The transaction requesting the lock.</param>
    /// <param name="resource">The resource to lock.</param>
    /// <param name="mode">The requested lock mode.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task that completes when the lock is granted.</returns>
    /// <exception cref="TransactionDeadlockException">Thrown when the request was chosen as a deadlock victim.</exception>
    /// <exception cref="TransactionLockTimeoutException">The timeout established by <see cref="EnterLockTimeout"/> expired for this wait.</exception>
    /// <exception cref="TransactionAbortedException">
    /// Thrown when <see cref="ReleaseAll"/> ended the owner while the request waited; when the
    /// owner's pending requests were abandoned and the modes it already holds on the resource do
    /// not cover the one requested; or, in the coordinator's engine mode, when the request had to
    /// wait and the database's storage went offline (its inner exception is the
    /// <see cref="StorageOfflineException"/>).
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// In the coordinator's engine mode, the request had to wait while its caller's flow holds the
    /// coordinator's statement apply gate. Nothing awaited inside the gate may wait: a statement
    /// acquires every lock its apply needs before it takes the gate, so a lock its apply
    /// re-requests is granted at once (see the class remarks).
    /// </exception>
    /// <remarks>
    /// <para>
    /// The request is granted when no other owner holds a mode it conflicts with and no other
    /// owner's request with a conflicting mode is queued ahead of its place: the end of the
    /// resource's queue or, for an owner that already holds the resource, just ahead of the first
    /// queued request that waits for it. Otherwise it waits there.
    /// </para>
    /// <para>
    /// In the coordinator's engine mode a request the table grants at once costs no more than a
    /// standalone one. One that has to wait observes the caller's token, any scoped lock timeout,
    /// and the storage going offline, which fails it (<see cref="Abandon"/>).
    /// </para>
    /// <para>
    /// One of the first requests in a queue may hold the calling thread for up to 300 microseconds
    /// to see whether its grant comes at once. The returned task is then complete although the
    /// request waited.
    /// </para>
    /// </remarks>
    public ValueTask AcquireAsync(
        TransactionSequence owner,
        LockResource resource,
        LockMode mode,
        CancellationToken cancellationToken = default)
    {
        if (TryAcquire(owner, resource, mode))
        {
            return ValueTask.CompletedTask;
        }

        return _abandon is null && _lockTimeout.Value == TimeSpan.Zero
            ? AcquireCoreAsync(owner, resource, mode, cancellationToken)
            : WaitAbandonableAsync(owner, resource, mode, cancellationToken);
    }

    /// <summary>
    /// Sets the timeout for each lock wait in the current execution flow until the returned scope
    /// is disposed. Nested scopes restore the previous value; concurrent flows remain independent.
    /// Zero disables the timeout. Uncontended grants do not create a timer.
    /// </summary>
    /// <param name="timeout">A non-negative duration of at most int.MaxValue milliseconds.</param>
    /// <returns>A scope disposed on the entering flow, in reverse nesting order.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is outside the supported range.</exception>
    /// <remarks>
    /// The scope covers nested index acquisitions as well as direct requests, in standalone and
    /// engine modes. A timeout removes the pending request and throws
    /// <see cref="TransactionLockTimeoutException"/>; grants the owner already holds stay held.
    /// </remarks>
    public IDisposable EnterLockTimeout(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, TimeSpan.FromMilliseconds(int.MaxValue));
        var scope = new LockTimeoutScope(this, _lockTimeout.Value);
        _lockTimeout.Value = timeout;
        return scope;
    }

    /// <summary>
    /// Installs the coordinator's engine mode (see the class remarks): from now on
    /// <see cref="ReleaseAll"/> leaves the release of every owner
    /// <paramref name="releaseOwedByManager"/> reports to the transaction manager, waits can
    /// be abandoned, and a request that would wait inside a statement apply is refused. Called
    /// once, by the coordinator, before the lock manager is shared.
    /// </summary>
    /// <param name="releaseOwedByManager">True for an owner the transaction manager still tracks.</param>
    /// <param name="insideApply">True while the calling flow holds the coordinator's statement apply gate.</param>
    /// <param name="database">The name of the database whose locks this manager arbitrates, for its diagnostics.</param>
    /// <exception cref="InvalidOperationException">The mode is already installed.</exception>
    internal void EnterEngineMode(Func<ulong, bool> releaseOwedByManager, Func<bool> insideApply, string database)
    {
        ArgumentNullException.ThrowIfNull(releaseOwedByManager);
        ArgumentNullException.ThrowIfNull(insideApply);

        if (_abandon is not null)
        {
            throw new InvalidOperationException(ErrorMessages.LockManagerEnterEngineModeFailure);
        }

        _releaseOwedByManager = releaseOwedByManager;
        _insideApply = insideApply;
        _database = database ?? string.Empty;
        _abandon = new CancellationTokenSource();
    }

    /// <summary>
    /// Ends every wait in progress and fails every later one, because the storage went offline.
    /// Idempotent: the first cause is kept.
    /// </summary>
    /// <param name="cause">The error that took the storage offline.</param>
    /// <exception cref="ArgumentNullException"><paramref name="cause"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The lock manager is not in engine mode.</exception>
    internal void Abandon(StorageOfflineException cause)
    {
        ArgumentNullException.ThrowIfNull(cause);

        var abandon = _abandon ?? throw new InvalidOperationException(ErrorMessages.LockManagerAbandonFailure);
        if (Interlocked.CompareExchange(ref _abandonCause, cause, null) is null)
        {
            // Asynchronously: the storage's offline hook may run under its locks.
            _ = abandon.CancelAsync();
            TransactionEventSource.Log.LockWaitsAbandoned(_database, cause);
        }
    }

    private async ValueTask WaitAbandonableAsync(TransactionSequence owner, LockResource resource, LockMode mode, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _abandonCause) is { } offline)
        {
            throw Abandoned(owner, resource, mode, offline);
        }

        // PostgreSQL never waits for a heavyweight lock while it holds a buffer content lock: an
        // LWLock has no deadlock detection (src/backend/storage/lmgr/README:20-29), so heap_delete
        // unlocks the buffer before it waits for the tuple lock and the deleting transaction
        // (src/backend/access/heap/heapam.c:2920-2923). The apply gate is this kernel's
        // equivalent: every writer, undo and prune of the database waits for it, and it is no
        // lock-table resource, so a request that waited under it would stall the whole database
        // and could close a cycle the detector never sees. The executors acquire every lock their
        // apply needs before they take the gate; a request that must wait inside it breaks that
        // order and is refused at once.
        if (_insideApply?.Invoke() == true)
        {
            throw WaitInsideApply(owner, resource, mode);
        }

        // Lock/latch order: wait before the coordinator's apply gate and before storage/index
        // latches. Timer cancellation only takes the partitions; dispose registrations/timers after
        // leaving them, so a callback draining there cannot deadlock with a grant or release.
        var timeout = _lockTimeout.Value;
        using var timer = timeout > TimeSpan.Zero ? new CancellationTokenSource(timeout) : null;
        if (timer is not null) { WaitTimerArmed?.Invoke(timer); }
        // Separate callbacks carry their cause into the queue arbitration. A later deadline
        // cannot relabel a completed wait while its continuation is delayed (PostgreSQL
        // src/backend/tcop/postgres.c:3590-3600 likewise reports the earlier timeout).
        await AcquireCoreAsync(owner, resource, mode, cancellationToken, timer?.Token ?? default,
            _abandon?.Token ?? default).ConfigureAwait(false);
    }

    private static TransactionAbortedException Abandoned(TransactionSequence owner, LockResource resource, LockMode mode, StorageOfflineException cause)
        => new(string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorLockManagerAbandonedFailure, owner, mode, resource), cause);

    private static InvalidOperationException WaitInsideApply(TransactionSequence owner, LockResource resource, LockMode mode)
        => new(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.LockManagerWaitInsideApplyFailure, owner, mode, resource));

    /// <remarks>
    /// An owner whose pending requests were abandoned (<see cref="AbandonPending"/>) is refused
    /// with <see cref="TransactionAbortedException"/> unless the modes it already holds on the
    /// resource cover the one requested.
    /// </remarks>
    /// <param name="owner">The transaction requesting the lock.</param>
    /// <param name="resource">The resource to lock.</param>
    /// <param name="mode">The requested lock mode.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <param name="timeoutToken">The individual lock timer's token.</param>
    /// <param name="abandonToken">The storage abandonment token.</param>
    private async ValueTask AcquireCoreAsync(
        TransactionSequence owner,
        LockResource resource,
        LockMode mode,
        CancellationToken cancellationToken,
        CancellationToken timeoutToken = default,
        CancellationToken abandonToken = default)
    {
        Waiter? waiter;
        List<Waiter>? granted = null;
        List<Waiter>? victims = null;
        bool deadlocked = false;
        int place = 0;

        using (HoldAll())
        {
            var entry = PartitionOf(resource).GetEntry(resource);

            if (!TryCountRequestLocked(entry, owner.Value, mode))
            {
                RemoveIfUnusedLocked(entry);
                throw new TransactionAbortedException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorLockManagerAcquireCoreAsyncFailure, owner, mode, resource));
            }

            if (CanGrantNewLocked(entry, owner.Value, mode, out place))
            {
                GrantLocked(entry, owner.Value, mode, queued: null, ref victims);
                UncountRequestLocked(owner.Value);
                WakeScheduledLocked(ref granted, ref victims);
                waiter = null;
            }
            else
            {
                // Queue the request at its place, then look for a cycle through it in the table as
                // it stands. First repair reversible queue edges; only an unavoidable
                // held-lock cycle needs a victim. Every new edge starts or ends at its
                // owner, so the search from the owner sees every cycle it closed. Taking it off
                // again restores the queue as it was, so it unblocks nobody.
                waiter = new Waiter(this, owner.Value, mode, entry, cancellationToken);
                EnqueueLocked(waiter, place);

                if (ClosesCycleLocked(owner.Value))
                {
                    if (TryReorderQueuesLocked())
                    {
                        WakeScheduledLocked(ref granted, ref victims);
                    }
                    else
                    {
                        DequeueLocked(waiter);
                        RemoveIfUnusedLocked(entry);
                        deadlocked = true;
                    }
                }
            }
        }

        if (waiter is null)
        {
            CompleteGranted(granted);
            FailDeadlocked(victims);
            return;
        }

        // The victim's refusal is raised after the lock is released, so the event is not written
        // under it; the lock table is already back to its state before the request.
        if (deadlocked)
        {
            TransactionEventSource.Log.DeadlockDetected(_database, owner, resource, mode);
            throw Deadlock(owner, resource, mode);
        }

        // A soft-cycle repair may have granted existing waiters, including this one.
        // Notify outside the partitions, as in every other grant path.
        CompleteGranted(granted);
        FailDeadlocked(victims);

        // A wait already costs a queued waiter and a registration, so its start is timed
        // whether or not anyone listens (plan D5 (b)): a listener that attaches during a long
        // wait still learns how long it lasted. Start and stop are written on this flow.
        long started = Stopwatch.GetTimestamp();
        bool startWritten = TransactionEventSource.Log.LockWaitStart(_database, owner, resource, mode);

        // Armed only while a listener takes warnings, and disposed when the wait ends.
        using var blockedReport = BlockedWaitReport.Arm(this, waiter, started);

        try
        {
            // Disposed as soon as the wait ends, before the stop is written, as it was before the
            // wait was traced: a late cancellation cannot reach CancelWaiter during a listener's
            // synchronous dispatch. The callback is static and the waiter its state, so a request
            // granted at once allocates no closure for a registration it never makes.
            using var registration = cancellationToken.Register(static state => ((Waiter)state!).Cancel(waitCancelled), waiter);
            using var timeoutRegistration = timeoutToken.Register(static state => ((Waiter)state!).Cancel(waitTimedOut), waiter);
            using var abandonRegistration = abandonToken.Register(static state => ((Waiter)state!).Cancel(waitAbandoned), waiter);
            if (place < MaxLooking) { LookForGrant(waiter.Completion.Task, place); }
            await waiter.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            BeforeWaitOutcome?.Invoke();
            if (TransactionEventSource.Log.IsEnabled())
            {
                TransactionEventSource.Log.LockWaitStop(_database, owner, resource, mode, WaitOutcome(waiter), startWritten, started);
            }
        }
    }

    /// <summary>
    /// Watches a request at the front of its queue for a moment, so that a grant that comes soon finds it awake.
    /// </summary>
    /// <param name="outcome">The end of the request's wait.</param>
    /// <param name="place">The number of requests before it in the queue.</param>
    /// <remarks>
    /// Waking a request that sleeps takes a thread of the pool and about as long as a short transaction. An engine
    /// that lets one writer in at a time would leave its lock unused for that long after every transaction. The
    /// request is in the queue already, so nothing changes in the order of the grants, the search for deadlocks, or
    /// what a cancellation, a timeout and an offline storage do to it. Where the waits are longer than a look, as
    /// behind a durable commit, the looks end in vain and the requests nearly stop to look. HotSpot's monitors spin
    /// before they block in the same way, for a time that grows and shrinks with their success (objectMonitor.cpp).
    /// </remarks>
    private void LookForGrant(Task outcome, int place)
    {
        if (Volatile.Read(ref _lookCredit) == 0)
        {
            if (Interlocked.Increment(ref _unlooked) < Volatile.Read(ref _lookEvery)) { return; }
            Volatile.Write(ref _unlooked, 0);
        }

        if (Interlocked.Increment(ref _looking) <= MaxLooking)
        {
            long started = Stopwatch.GetTimestamp();
            while (!outcome.IsCompleted && Stopwatch.GetElapsedTime(started) < LookTime * (place + 1))
            {
                Thread.SpinWait(8);
            }

            CountLook(outcome.IsCompletedSuccessfully);
        }

        Interlocked.Decrement(ref _looking);
    }

    // Two requests may count at the same time and one of the two is lost. Nobody relies on the exact numbers.
    private void CountLook(bool found)
    {
        int credit = Volatile.Read(ref _lookCredit);

        if (found)
        {
            Volatile.Write(ref _lookCredit, credit == 0 ? maxLookCredit : Math.Min(credit + 1, maxLookCredit));
            Volatile.Write(ref _lookEvery, minLookEvery);
        }
        else if (credit != 0)
        {
            Volatile.Write(ref _lookCredit, credit - 1);
        }
        else
        {
            Volatile.Write(ref _lookEvery, Math.Min(Volatile.Read(ref _lookEvery) * 2, maxLookEvery));
        }
    }

    /// <summary>
    /// Names how a finished wait ended: granted; canceled by its caller; timed out; failed because its owner's
    /// transaction ended (<see cref="FailEnded"/>); chosen as a deadlock victim after a grant
    /// closed a cycle through it (<see cref="FailDeadlocked"/>); or abandoned because the storage
    /// went offline. Cancellation callbacks preserve the cause that removed the request.
    /// </summary>
    private static string WaitOutcome(Waiter waiter) => waiter.CancellationOutcome ?? (waiter.Completion.Task.Status switch
    {
        TaskStatus.RanToCompletion => waitGranted,
        _ when waiter.Completion.Task.Exception?.InnerException is TransactionDeadlockException => waitDeadlock,
        _ => waitEnded,
    });

    private static TransactionDeadlockException Deadlock(TransactionSequence owner, LockResource resource, LockMode mode)
        => new(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.LockManagerDeadlockFailure, owner, mode, resource));

    /// <summary>
    /// Attempts to acquire a lock without waiting.
    /// </summary>
    /// <param name="owner">The transaction requesting the lock.</param>
    /// <param name="resource">The resource to lock.</param>
    /// <param name="mode">The requested lock mode.</param>
    /// <returns>True when the lock was granted immediately; otherwise false.</returns>
    /// <remarks>
    /// Grants on the terms <see cref="AcquireAsync"/> does: a request that would queue behind
    /// another owner's queued request returns false. Returns false for an owner whose pending
    /// requests were abandoned (<see cref="AbandonPending"/>), unless the modes it already holds
    /// on the resource cover the one requested.
    /// </remarks>
    public bool TryAcquire(TransactionSequence owner, LockResource resource, LockMode mode)
    {
        var partition = PartitionOf(resource);

        lock (partition.Sync)
        {
            var entry = partition.GetEntry(resource);

            if (!CanGrantNewLocked(entry, owner.Value, mode, out _))
            {
                return false;
            }

            byte held = entry.GetModes(owner.Value);
            byte holds = (byte)(held | Bit(mode));

            if (holds == held)
            {
                return true;
            }

            var owners = OwnersOf(owner.Value);
            bool search;

            lock (owners.Sync)
            {
                var record = owners.GetOwner(owner.Value);

                if (record.Abandoned && !Covers(held, mode))
                {
                    RemoveIfUnusedLocked(entry);
                    return false;
                }

                // A grant beside queued requests can close a cycle through a request the owner has
                // queued itself. Only a search over the whole table sees it.
                search = record.Pending != 0 && entry.Waiters.Count != 0;

                if (!search)
                {
                    record.Note(entry, held);
                }
            }

            if (!search)
            {
                entry.SetModes(owner.Value, holds);
                return true;
            }
        }

        return TryAcquireAndSearch(owner, resource, mode);
    }

    private bool TryAcquireAndSearch(TransactionSequence owner, LockResource resource, LockMode mode)
    {
        List<Waiter>? granted = null;
        List<Waiter>? victims = null;

        using (HoldAll())
        {
            var entry = PartitionOf(resource).GetEntry(resource);

            if (!CanGrantNewLocked(entry, owner.Value, mode, out _) || !TryCountRequestLocked(entry, owner.Value, mode))
            {
                RemoveIfUnusedLocked(entry);
                return false;
            }

            GrantLocked(entry, owner.Value, mode, queued: null, ref victims);
            UncountRequestLocked(owner.Value);
            WakeScheduledLocked(ref granted, ref victims);
        }

        CompleteGranted(granted);
        FailDeadlocked(victims);
        return true;
    }

    /// <summary>
    /// Marks the grants already held by an owner before an unwritten statement takes locks.
    /// </summary>
    /// <param name="owner">The transaction whose existing grants must be preserved.</param>
    /// <returns>An allocation-free mark for this manager and owner.</returns>
    /// <remarks>The caller serializes statements and lock requests within the owner.</remarks>
    public LockStatementMark MarkStatement(TransactionSequence owner)
    {
        var owners = OwnersOf(owner.Value);

        lock (owners.Sync)
        {
            return new LockStatementMark(this, owner,
                owners.Owners.TryGetValue(owner.Value, out var record) ? record.Stamp : 0);
        }
    }

    /// <summary>
    /// Releases resources first granted to the owner after a statement mark and wakes their
    /// queues, without ending the owner or releasing any resource held at the mark.
    /// </summary>
    /// <param name="mark">The mark created before the statement acquired locks.</param>
    /// <exception cref="ArgumentException">The mark is default or belongs to another manager.</exception>
    /// <remarks>
    /// The caller must have no surviving writes since the mark and no pending lock requests:
    /// it has not applied, or its failed statement bracket has been fully rolled back physically.
    /// This operation performs no undo. Re-grants and upgrades of a resource held at the mark are
    /// retained in full; no downgrade occurs. An abandoned owner keeps all grants until its deferred
    /// undo completes. In engine mode surviving writes retain transaction-duration locking. To retain a completed arbitration wait's row across
    /// restarts, take a new mark after its grant. Use marks within the same transaction lifetime.
    /// </remarks>
    public void ReleaseSince(LockStatementMark mark)
    {
        if (!ReferenceEquals(mark.Manager, this))
        {
            throw new ArgumentException(ErrorMessages.LockStatementMarkInvalid, nameof(mark));
        }

        var owners = OwnersOf(mark.Owner.Value);
        LockOwner? record;
        OwnedGrant[] released;

        lock (owners.Sync)
        {
            if (!owners.Owners.TryGetValue(mark.Owner.Value, out record) || record.Abandoned)
            {
                return;
            }

            released = record.GrantsSince(mark.GrantSequence);
        }

        if (released.Length == 0)
        {
            return;
        }

        // The owner lists them until they are off the table, so an end that begins meanwhile
        // visits them too: when it returns, nothing of the owner is left.
        ReleaseGrants(mark.Owner.Value, released);

        lock (owners.Sync)
        {
            // Such an end reads the list without the lock, and drops it with the owner.
            if (!record.Abandoned)
            {
                record.Drop(mark.GrantSequence, released[^1].Stamp);
            }
        }
    }

    // Control order: manager registration -> context admission, both released before
    // the version store's or the lock table's. Physical undo takes apply gate -> store monitor
    // (released before index/page latches), then the lock table's only after every undo
    // bracket commits. Model callbacks take their monitor only after store/page latches
    // are released. Model code can record ledger entries or read pages under that monitor,
    // but never retains it while entering admission or waiting for the apply gate; neither
    // ledger nor page latches can therefore wait back on a model monitor.
    // No lock-table monitor spans storage, an await, manager admission,
    // or a grant notification. This covers create/release versus grants, rollback-to versus
    // release (context admission excludes a second control), failed undo (all locks stay),
    // and root end/disposal (the apply count drains undo before ReleaseAllUnfiltered).
    // Owner statements/lock requests are serialized with controls by their model session;
    // other owners may queue/cancel/end at any point. Holding every partition linearizes their graph changes.
    internal byte HeldModes(TransactionSequence owner, LockResource resource)
    {
        var partition = PartitionOf(resource);

        lock (partition.Sync)
        {
            return partition.Find(resource)?.GetModes(owner.Value) ?? 0;
        }
    }

    internal void CreateUndoMarker(TransactionSequence owner, TransactionUndoMarker marker)
    {
        var owners = OwnersOf(owner.Value);

        lock (owners.Sync)
        {
            marker.LockPosition = (owners.GetOwner(owner.Value).Changes ??= new()).Count;
        }
    }

    internal void ReleaseUndoMarkers(TransactionSequence owner, bool anyMarkers)
    {
        // Child effects already share the parent's journal. Dropping its last marker
        // transfers every grant to the root without inspecting or changing the table.
        if (anyMarkers) { return; }
        var owners = OwnersOf(owner.Value);

        lock (owners.Sync)
        {
            if (owners.Owners.TryGetValue(owner.Value, out var record)) { record.Changes = null; }
        }
    }

    internal void RollbackToUndoMarker(TransactionSequence owner, TransactionUndoMarker marker)
    {
        List<Waiter>? granted = null;
        List<Waiter>? victims = null;

        using (HoldAll())
        {
            var owners = OwnersOf(owner.Value);

            lock (owners.Sync)
            {
                if (owners.Owners.TryGetValue(owner.Value, out var record) && record.Changes is { } changes)
                {
                    for (int i = changes.Count - 1; i >= marker.LockPosition; i--)
                    {
                        var change = changes[i];
                        // A statement that was given back may have released the entry already.
                        if (change.Entry.GetModes(owner.Value) == 0) { continue; }
                        if (change.Before == 0) { change.Entry.RemoveHolder(owner.Value); }
                        else { change.Entry.SetModes(owner.Value, change.Before); }
                        LeftLocked(change.Entry);
                    }

                    record.Forget(marker.LockPosition);
                }
            }

            // The graph is derived from current holdings and queue order. Schedule all
            // affected queues before notification; downgrades remove edges and may grant
            // waiters just as a full release does, including uniqueness key locks.
            WakeScheduledLocked(ref granted, ref victims);
        }

        CompleteGranted(granted);
        FailDeadlocked(victims);
    }

    /// <summary>
    /// Releases every lock held by the specified transaction, and fails its pending
    /// requests with <see cref="TransactionAbortedException"/>: the call ends the
    /// owner's participation in the lock table.
    /// </summary>
    /// <param name="owner">The transaction whose locks are released.</param>
    /// <remarks>
    /// <para>
    /// The owner's own pending requests fail with <see cref="TransactionAbortedException"/>
    /// instead of staying queued: a grant that arrived after the owner ended would hold
    /// the resource for a transaction that can never release it again. Neo4j's lock
    /// client does the same when its transaction is terminated: the wait loop checks the
    /// stopped flag and throws (<c>community/lock/.../forseti/ForsetiClient.java:1081-1085</c>,
    /// checked at <c>:230</c>). A request queued after this call is not seen here, so a
    /// caller that can race an end checks its transaction after the grant and releases it.
    /// </para>
    /// <para>
    /// In the coordinator's engine mode the call releases nothing for a transaction the manager
    /// still tracks. The manager removes a transaction from its active table before it releases
    /// the transaction's locks, so either it still tracks the owner here, and its release comes
    /// later and covers every grant made by now, or it has released already, and this call
    /// releases what was granted since.
    /// </para>
    /// </remarks>
    public void ReleaseAll(TransactionSequence owner)
    {
        if (_releaseOwedByManager is { } owedByManager && owedByManager(owner.Value))
        {
            return;
        }

        ReleaseAllUnfiltered(owner);
    }

    /// <summary>
    /// Gets whether the owner may hold or wait for a lock, without taking the table's lock.
    /// </summary>
    /// <param name="owner">The transaction to look for.</param>
    /// <returns>
    /// False when the owner has made no request that this call can see; true when it has, or when
    /// another owner that shares its count has.
    /// </returns>
    internal bool MayOwn(TransactionSequence owner) => Volatile.Read(ref OwnersOf(owner.Value).Count) != 0;

    /// <summary>
    /// Releases every lock of the owner and fails its pending requests, whatever the engine
    /// mode: the transaction manager's own release, at the moment the owner leaves its active
    /// table.
    /// </summary>
    /// <param name="owner">The transaction whose locks are released.</param>
    internal void ReleaseAllUnfiltered(TransactionSequence owner)
    {
        var owners = OwnersOf(owner.Value);
        LockOwner? record;
        bool pending;

        lock (owners.Sync)
        {
            if (!owners.Owners.TryGetValue(owner.Value, out record))
            {
                return;
            }

            // A request counts itself in the same step in which it finds its owner open, so it is
            // seen here or refused.
            pending = record.Pending != 0;

            // Closed until it is dropped. With no request under way the owner gets no new grant and
            // queues nothing, so its grants can be read without the lock, and no search finds it
            // waiting while it still holds an entry the release has not visited.
            record.Abandoned = true;
        }

        // Only the owner's entries can change: a request waits only for the grants and the
        // requests queued ahead of it on its own entry, so the owner's grants and requests
        // block nobody anywhere else.
        if (!pending)
        {
            ReleaseGrants(owner.Value, CollectionsMarshal.AsSpan(record.Grants));

            lock (owners.Sync)
            {
                owners.Remove(owner.Value, record);
            }

            return;
        }

        List<Waiter>? granted = null;
        List<Waiter>? ended = null;
        List<Waiter>? victims = null;

        // The request can be granted until every partition is held, so the grants are read here.
        using (HoldAll())
        {
            lock (owners.Sync)
            {
                // The owner's record of now: another release can have dropped the one closed above,
                // and a late request listed the owner again.
                if (!owners.Remove(owner.Value, out record))
                {
                    return;
                }
            }

            DequeueOwnerLocked(owner.Value, ref ended);

            foreach (var grant in record.Grants)
            {
                if (grant.Entry.RemoveHolder(owner.Value))
                {
                    LeftLocked(grant.Entry);
                }
            }

            // Wake the requests queued there in FIFO order.
            WakeScheduledLocked(ref granted, ref victims);
        }

        CompleteGranted(granted);
        FailEnded(owner, ended);
        FailDeadlocked(victims);
        TrimTable();
    }

    /// <summary>
    /// Takes the owner's grants off their entries, the latest first and one partition at a time,
    /// and wakes the requests queued on them in FIFO order.
    /// </summary>
    private void ReleaseGrants(ulong owner, ReadOnlySpan<OwnedGrant> grants)
    {
        List<Waiter>? granted = null;
        List<Waiter>? victims = null;
        List<LockEntry>? queues = null;
        bool trim = false;

        for (int i = grants.Length - 1; i >= 0; i--)
        {
            // The entry is the table's as long as the owner holds a grant on it.
            var entry = grants[i].Entry;
            var partition = PartitionOf(entry.Resource);

            lock (partition.Sync)
            {
                if (!entry.RemoveHolder(owner))
                {
                    continue;
                }

                if (entry.Waiters.Count == 0)
                {
                    RemoveIfUnusedLocked(entry);
                    trim |= partition.HasManyFreePlaces;
                }
                else if (queues is not null || !TryWakeLocked(entry, ref granted))
                {
                    // From here on the queues wait for each other, so they wake in the same order.
                    (queues ??= new()).Add(entry);
                }
            }
        }

        if (queues is not null)
        {
            using (HoldAll())
            {
                // The entry scheduled last wakes first.
                for (int i = queues.Count - 1; i >= 0; i--)
                {
                    // An entry with a queued request is the table's. Whoever took the last request
                    // off this one meanwhile also removed the entry if nothing was left in it.
                    if (queues[i].Waiters.Count != 0)
                    {
                        ScheduleWakeLocked(queues[i]);
                    }
                }

                WakeScheduledLocked(ref granted, ref victims);
            }
        }

        // Every grant of the owner is off the table before anyone runs on.
        CompleteGranted(granted);
        FailDeadlocked(victims);

        if (trim)
        {
            TrimTable();
        }
    }

    /// <summary>
    /// Fails the owner's queued requests with <see cref="TransactionAbortedException"/>,
    /// as <see cref="ReleaseAll"/> does, but keeps every lock the owner holds.
    /// </summary>
    /// <param name="owner">The transaction that ended while its locks stay held.</param>
    /// <remarks>
    /// The end of a rolled-back writer whose undo is deferred (#1226): its transaction
    /// has ended, so a request it still has queued must not wait for a grant, but its
    /// granted locks protect versions the undo has not removed yet and stay until the
    /// manager releases them. A request queued behind a removed one may then be granted.
    /// <para>
    /// The owner stays abandoned until <see cref="ReleaseAll"/>: a request it makes in the
    /// meantime (a late operation of the ended transaction) is refused unless the modes the
    /// owner already holds on the resource cover it, instead of queuing. A queued request
    /// would join the wait-for graph, where a live transaction could be chosen as the deadlock
    /// victim of a transaction that has already ended, and a new grant would stay held until
    /// the deferred undo completes, because only the manager releases a tracked transaction's
    /// locks.
    /// </para>
    /// </remarks>
    internal void AbandonPending(TransactionSequence owner)
    {
        List<Waiter>? granted = null;
        List<Waiter>? ended = null;
        List<Waiter>? victims = null;

        using (HoldAll())
        {
            var owners = OwnersOf(owner.Value);

            lock (owners.Sync)
            {
                var record = owners.GetOwner(owner.Value);
                record.Abandoned = true;
                record.Pending = 0;
            }

            DequeueOwnerLocked(owner.Value, ref ended);
            WakeScheduledLocked(ref granted, ref victims);
        }

        CompleteGranted(granted);
        FailEnded(owner, ended);
        FailDeadlocked(victims);
    }

    private void CompleteGranted(List<Waiter>? granted)
    {
        if (granted is null)
        {
            return;
        }

        foreach (var waiter in granted)
        {
            BeforeGrantNotification?.Invoke();
            waiter.Completion.TrySetResult();
        }
    }

    private static void FailEnded(TransactionSequence owner, List<Waiter>? ended)
    {
        if (ended is null)
        {
            return;
        }

        foreach (var waiter in ended)
        {
            waiter.Completion.TrySetException(new TransactionAbortedException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorLockManagerFailEndedFailure, owner, waiter.Mode, waiter.Resource)));
        }
    }

    /// <summary>
    /// Fails the queued requests a grant left on a wait-for cycle (<see cref="FailCyclesThroughLocked"/>)
    /// with <see cref="TransactionDeadlockException"/>, outside the lock.
    /// </summary>
    private void FailDeadlocked(List<Waiter>? victims)
    {
        if (victims is null)
        {
            return;
        }

        foreach (var waiter in victims)
        {
            var owner = new TransactionSequence(waiter.Owner);
            TransactionEventSource.Log.DeadlockDetected(_database, owner, waiter.Resource, waiter.Mode);
            waiter.Completion.TrySetException(Deadlock(owner, waiter.Resource, waiter.Mode));
        }
    }

    private void CancelWaiter(Waiter waiter, string outcome)
    {
        List<Waiter>? granted = null;
        List<Waiter>? victims = null;
        bool removed;

        using (HoldAll())
        {
            // A request already granted, failed or canceled has left its queue. One that leaves
            // it now may unblock the requests queued behind it.
            if (removed = waiter.Entry.Waiters.Remove(waiter))
            {
                waiter.CancellationOutcome = outcome;
                UntrackWaitLocked(waiter);
                LeftLocked(waiter.Entry);
                WakeScheduledLocked(ref granted, ref victims);
            }
        }

        // Grant/end and cancellation arbitrate with the table held. Once a grant removed the waiter,
        // its completion owns the outcome even if its asynchronous notification has not run.
        if (removed)
        {
            if (outcome == waitTimedOut)
            {
                waiter.Completion.TrySetException(new TransactionLockTimeoutException(new OperationCanceledException()));
            }
            else if (outcome == waitAbandoned)
            {
                waiter.Completion.TrySetException(Abandoned(new TransactionSequence(waiter.Owner), waiter.Resource,
                    waiter.Mode, Volatile.Read(ref _abandonCause)!));
            }
            else { waiter.Completion.TrySetCanceled(waiter.CallerToken); }
        }
        CompleteGranted(granted);
        FailDeadlocked(victims);
    }

    /// <summary>
    /// Counts a request among its owner's requests under way, unless the owner is abandoned and
    /// the request must be refused: everything except a request the modes the owner already holds
    /// on the resource cover, whose grant changes nothing for anyone else, because every mode it
    /// conflicts with already conflicts with one the owner holds (the engines' writer-lock helpers
    /// re-request the database lock their transaction holds, then see the end and give the grant
    /// back).
    /// </summary>
    /// <remarks>
    /// The check and the count are one step under the owner's partition. An end that closed the
    /// owner before it is seen here, and one that closes the owner after it sees the request and
    /// waits until every partition is free (<see cref="ReleaseAllUnfiltered"/>). A covered request
    /// of an abandoned owner is always granted at once, so it never queues.
    /// </remarks>
    private bool TryCountRequestLocked(LockEntry entry, ulong owner, LockMode mode)
    {
        var owners = OwnersOf(owner);

        lock (owners.Sync)
        {
            var record = owners.GetOwner(owner);

            if (record.Abandoned && !Covers(entry.GetModes(owner), mode))
            {
                return false;
            }

            record.Pending++;
            return true;
        }
    }

    // A counted request was granted, or left its queue without a grant.
    private void UncountRequestLocked(ulong owner)
    {
        var owners = OwnersOf(owner);

        lock (owners.Sync)
        {
            owners.Owners[owner].Pending--;
        }
    }

    // Whether every mode the requested one conflicts with already conflicts with a mode held.
    private static bool Covers(byte held, LockMode mode) => (_conflicts[(int)mode] & ~_heldConflicts[held]) == 0;

    // A refused request, a dequeued waiter or a release may have left the entry with nothing in it.
    // An entry the wake list still holds is removed when the list is walked.
    private void RemoveIfUnusedLocked(LockEntry entry)
    {
        if (!entry.IsHeld && entry.Waiters.Count == 0 && !entry.WakeScheduled)
        {
            PartitionOf(entry.Resource).Remove(entry);
        }
    }

    // Runs after a release has told every waiter, because a trim allocates the smaller table.
    private void TrimTable()
    {
        foreach (var partition in _resources)
        {
            lock (partition.Sync)
            {
                if (partition.HasManyFreePlaces)
                {
                    partition.Trim();
                }
            }
        }
    }

    // The fraction of the golden ratio spreads neighboring ids over the partitions.
    private ResourcePartition PartitionOf(LockResource resource)
        => _resources[(int)(((resource.EntryId + (resource.ObjectId * 31) + (ulong)resource.Kind) * goldenRatio) >> (64 - partitionBits))];

    private OwnerPartition OwnersOf(ulong owner) => _owners[(int)((owner * goldenRatio) >> (64 - partitionBits))];

    private const ulong goldenRatio = 0x9E3779B97F4A7C15;

    private static TPartition[] CreatePartitions<TPartition>() where TPartition : new()
    {
        var partitions = new TPartition[1 << partitionBits];

        for (int i = 0; i < partitions.Length; i++)
        {
            partitions[i] = new TPartition();
        }

        return partitions;
    }

    /// <summary>
    /// Takes every resource partition, in order, until the result is disposed.
    /// </summary>
    private TableHold HoldAll() => new(_resources);

    private static byte Bit(LockMode mode) => (byte)(1 << (int)mode);

    // Whether a request for the mode conflicts with the modes a mask holds.
    private static bool Conflicts(byte held, LockMode requested) => (held & _conflicts[(int)requested]) != 0;

    private static bool Conflicts(LockMode queued, LockMode requested) => (Bit(queued) & _conflicts[(int)requested]) != 0;

    private static byte[] BuildConflicts()
    {
        var conflicts = new byte[modeCount];
        for (int held = 0; held < modeCount; held++)
        {
            for (int requested = 0; requested < modeCount; requested++)
            {
                if (!_compatible[held, requested])
                {
                    conflicts[held] |= (byte)(1 << requested);
                }
            }
        }

        return conflicts;
    }

    private static byte[] BuildHeldConflicts()
    {
        var conflicts = new byte[allModes + 1];
        for (int mask = 1; mask <= allModes; mask++)
        {
            for (int mode = 0; mode < modeCount; mode++)
            {
                if ((mask & (1 << mode)) != 0)
                {
                    conflicts[mask] |= _conflicts[mode];
                }
            }
        }

        return conflicts;
    }

    /// <summary>
    /// Whether a new request can be granted now, and otherwise its place in the entry's queue
    /// (#1390 review). A request is granted when no other owner holds a mode it conflicts with
    /// and no request of another owner ahead of its place conflicts with it, so a stream of
    /// compatible grants cannot pass a waiting request for as long as the stream lasts. A request
    /// of an owner that holds nothing on the resource takes its place at the end of the queue. One
    /// of an owner that holds the resource takes it ahead of the first queued request that waits
    /// for the owner (one whose mode conflicts with a mode the owner holds), which cannot be
    /// granted before the owner ends anyway; so a re-grant, which a statement apply makes inside
    /// the coordinator's gate, is granted at once, since every request it conflicts with is behind
    /// that place. That is PostgreSQL's lock manager: <c>LockAcquireExtended</c> queues a request
    /// that conflicts with a queued one (<c>src/backend/storage/lmgr/lock.c:1136-1143</c>), and
    /// <c>JoinWaitQueue</c> places a holder's request ahead of the first waiter that waits for it
    /// and grants it there when nothing ahead conflicts (<c>proc.c:1264-1314</c>).
    /// </summary>
    /// <param name="entry">The resource's entry.</param>
    /// <param name="owner">The owner requesting the grant.</param>
    /// <param name="mode">The requested mode.</param>
    /// <param name="place">The index the request takes in the queue if it is not granted.</param>
    private static bool CanGrantNewLocked(LockEntry entry, ulong owner, LockMode mode, out int place)
    {
        byte held = 0;
        bool blocked = false;
        foreach (var (holder, modes) in entry.Holders)
        {
            if (holder == owner)
            {
                held = modes;
            }
            else if (Conflicts(modes, mode))
            {
                blocked = true;
            }
        }

        var waiters = entry.Waiters;
        place = waiters.Count;
        byte ahead = 0;
        for (int i = 0; i < waiters.Count; i++)
        {
            var waiter = waiters[i];
            if (waiter.Owner == owner)
            {
                continue;
            }

            if (Conflicts(held, waiter.Mode))
            {
                place = i;
                break;
            }

            ahead |= Bit(waiter.Mode);
        }

        return !blocked && (ahead & _conflicts[(int)mode]) == 0;
    }

    /// <summary>
    /// Whether a queued request can be granted now: no other owner holds a mode it conflicts with,
    /// and no request of another owner queued ahead of it conflicts with it, as PostgreSQL's
    /// <c>ProcLockWakeup</c> decides (<c>src/backend/storage/lmgr/proc.c:1828-1863</c>).
    /// </summary>
    /// <param name="entry">The resource's entry.</param>
    /// <param name="queued">The queued request.</param>
    /// <param name="ahead">A superset of the modes requested ahead of it, which saves the walk of the queue when none conflicts.</param>
    private static bool CanGrantQueuedLocked(LockEntry entry, Waiter queued, byte ahead)
    {
        foreach (var (holder, held) in entry.Holders)
        {
            if (holder != queued.Owner && Conflicts(held, queued.Mode))
            {
                return false;
            }
        }

        if ((ahead & _conflicts[(int)queued.Mode]) == 0)
        {
            return true;
        }

        foreach (var waiter in entry.Waiters)
        {
            if (ReferenceEquals(waiter, queued))
            {
                break;
            }

            if (waiter.Owner != queued.Owner && Conflicts(waiter.Mode, queued.Mode))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Grants the mode to the owner, which keeps every mode it held (#1390 review), and takes the
    /// request the grant answers off its queue. A first grant of the resource to the owner lists it
    /// among the owner's resources.
    /// </summary>
    /// <remarks>
    /// The table used to keep only the owner's strongest mode by a fixed order (IS, S, IX, U, X),
    /// which the five modes do not have: intent-exclusive then update kept update, which allows
    /// shared, and lost intent-exclusive's conflict with it, so another owner's shared request
    /// queued before the update had no wait-for edge although nothing could grant it, and
    /// intent-exclusive then shared let another owner's intent-exclusive through. PostgreSQL keeps
    /// the same mask per holder (<c>holdMask</c>, <c>src/backend/storage/lmgr/lock.c:1702-1709</c>).
    /// </remarks>
    /// <param name="entry">The resource's entry.</param>
    /// <param name="owner">The owner granted the mode.</param>
    /// <param name="mode">The mode granted.</param>
    /// <param name="queued">The owner's queued request this grant answers, which leaves its queue; null for a new request.</param>
    /// <param name="victims">Collects the queued requests the grant leaves on a wait-for cycle, failed by the caller outside the lock.</param>
    private void GrantLocked(LockEntry entry, ulong owner, LockMode mode, Waiter? queued, ref List<Waiter>? victims)
    {
        byte held = entry.GetModes(owner);
        byte holds = (byte)(held | Bit(mode));
        if (holds != held)
        {
            var owners = OwnersOf(owner);

            lock (owners.Sync)
            {
                owners.GetOwner(owner).Note(entry, held);
            }

            entry.SetModes(owner, holds);
        }

        if (queued is not null)
        {
            entry.Waiters.Remove(queued);
            UntrackWaitLocked(queued);
        }

        // A grant adds wait-for edges when it gives the owner a mode that another owner's request
        // queued here conflicts with and nothing the owner held did: a holder's request granted at
        // its place, ahead of requests behind it. The search a request runs when it queues cannot
        // see them, because they did not exist then. With the five modes and the queue's places,
        // each such request already waits for the owner through a request ahead of it (the
        // Transactions DESIGN.md, "Grants respect the queue"), so no grant closes a cycle; the
        // search stays as a check of that argument. It can find a cycle only through a request the
        // owner itself still has queued (an owner with no queued request is not waiting), so only
        // then does the grant search, from each of those requests.
        if (holds != held && _waiting.Count != 0 && _waiting.ContainsKey(owner) && AddsEdgeLocked(entry, owner, held, mode))
        {
            FailCyclesThroughLocked(owner, ref victims);
        }
    }

    /// <summary>
    /// Queues a request: at its place in its entry's queue (<see cref="CanGrantNewLocked"/>) and among
    /// its owner's queued requests (the detector's edges). Its owner counted it already.
    /// </summary>
    private void EnqueueLocked(Waiter waiter, int place)
    {
        waiter.Entry.Enqueue(waiter, place);

        if (!_waiting.TryGetValue(waiter.Owner, out var queued))
        {
            queued = new List<Waiter>(1);
            _waiting[waiter.Owner] = queued;
        }

        queued.Add(waiter);
    }

    /// <summary>Takes a queued request off its entry and its owner's queued requests.</summary>
    private void DequeueLocked(Waiter waiter)
    {
        waiter.Entry.Waiters.Remove(waiter);
        UntrackWaitLocked(waiter);
    }

    private void UntrackWaitLocked(Waiter waiter)
    {
        if (_waiting.TryGetValue(waiter.Owner, out var queued) && queued.Remove(waiter))
        {
            UncountRequestLocked(waiter.Owner);

            if (queued.Count == 0)
            {
                _waiting.Remove(waiter.Owner);
            }
        }
    }

    /// <summary>
    /// Takes every queued request of the owner off its entry, for the caller to fail outside the
    /// lock, and schedules each entry's wake-up.
    /// </summary>
    private void DequeueOwnerLocked(ulong owner, ref List<Waiter>? dequeued)
    {
        if (!_waiting.Remove(owner, out var queued))
        {
            return;
        }

        foreach (var waiter in queued)
        {
            waiter.Entry.Waiters.Remove(waiter);
            LeftLocked(waiter.Entry);
            (dequeued ??= new()).Add(waiter);
        }
    }

    /// <summary>
    /// After a grant or a queued request left the entry: schedules the wake-up of the requests
    /// still queued there, or removes the entry when nothing is left in it.
    /// </summary>
    private void LeftLocked(LockEntry entry)
    {
        if (entry.Waiters.Count != 0)
        {
            ScheduleWakeLocked(entry);
        }
        else
        {
            RemoveIfUnusedLocked(entry);
        }
    }

    private void ScheduleWakeLocked(LockEntry entry)
    {
        if (!entry.WakeScheduled)
        {
            entry.WakeScheduled = true;
            _wake.Add(entry);
        }
    }

    /// <summary>
    /// Walks the queue of every entry scheduled for a wake-up, which a walk can schedule again (a
    /// grant can fail a deadlock victim queued anywhere), until none is left. Each walk that
    /// schedules another grants or fails a request, so the list drains.
    /// </summary>
    private void WakeScheduledLocked(ref List<Waiter>? granted, ref List<Waiter>? victims)
    {
        var wake = _wake;
        while (wake.Count != 0)
        {
            var entry = wake[^1];
            wake.RemoveAt(wake.Count - 1);
            entry.WakeScheduled = false;
            WakeLocked(entry, ref granted, ref victims);
            RemoveIfUnusedLocked(entry);
        }
    }

    /// <summary>
    /// Grants, in queue order, every request queued on the entry that can be granted now
    /// (<see cref="CanGrantQueuedLocked"/>), as PostgreSQL's <c>ProcLockWakeup</c> does
    /// (<c>src/backend/storage/lmgr/proc.c:1828-1863</c>). A grant only adds a holder and takes a
    /// request off the queue behind the ones already passed over, so none of those becomes
    /// grantable by it; a deadlock victim the grant fails schedules its entry again.
    /// </summary>
    private void WakeLocked(LockEntry entry, ref List<Waiter>? granted, ref List<Waiter>? victims)
    {
        var waiters = entry.Waiters;
        byte ahead = 0;
        for (int i = 0; i < waiters.Count;)
        {
            var waiter = waiters[i];
            if (CanGrantQueuedLocked(entry, waiter, ahead))
            {
                // Takes the request off the queue, so the next one is at the same index.
                int orderVersion = entry.OrderVersion;
                GrantLocked(entry, waiter.Owner, waiter.Mode, waiter, ref victims);
                (granted ??= new()).Add(waiter);
                if (entry.OrderVersion != orderVersion) { i = 0; ahead = 0; }
            }
            else
            {
                ahead |= Bit(waiter.Mode);
                i++;
            }
        }
    }

    /// <summary>
    /// Does the walk of <see cref="WakeLocked"/> with only the entry's partition held, for as long
    /// as no grant needs a search: a grant can close a cycle only through another request its owner
    /// has queued, and a search needs the whole table.
    /// </summary>
    /// <param name="entry">The entry whose queue is walked.</param>
    /// <param name="granted">Collects the requests granted, completed by the caller outside the lock.</param>
    /// <returns>False when the walk stopped at such a request and has to be done with every partition held.</returns>
    private bool TryWakeLocked(LockEntry entry, ref List<Waiter>? granted)
    {
        var waiters = entry.Waiters;
        List<Waiter>? victims = null;
        byte ahead = 0;

        lock (_waitingSync)
        {
            for (int i = 0; i < waiters.Count;)
            {
                var waiter = waiters[i];

                if (!CanGrantQueuedLocked(entry, waiter, ahead))
                {
                    ahead |= Bit(waiter.Mode);
                    i++;
                    continue;
                }

                if (_waiting[waiter.Owner].Count != 1)
                {
                    return false;
                }

                // Takes the request off the queue, so the next one is at the same index.
                GrantLocked(entry, waiter.Owner, waiter.Mode, waiter, ref victims);
                (granted ??= new()).Add(waiter);
            }
        }

        return true;
    }

    // Whether the grant of the mode to the owner, which held the modes in held before, gives
    // another owner's queued request on the entry a wait-for edge it did not have.
    private static bool AddsEdgeLocked(LockEntry entry, ulong owner, byte held, LockMode granted)
    {
        foreach (var waiter in entry.Waiters)
        {
            if (waiter.Owner != owner && Conflicts(granted, waiter.Mode) && !Conflicts(held, waiter.Mode))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// After a grant to an owner that still has requests queued: fails each of those requests from
    /// which the owner can reach itself in the wait-for graph. Failing them breaks every cycle the
    /// grant closed, because each such cycle leaves the owner through one of them.
    /// </summary>
    private void FailCyclesThroughLocked(ulong owner, ref List<Waiter>? victims)
    {
        var queued = _waiting[owner];

        for (int i = queued.Count - 1; i >= 0; i--)
        {
            var waiter = queued[i];
            var frontier = _searchFrontier;
            frontier.Clear();
            PushBlockersLocked(waiter, frontier);

            if (ReachesLocked(owner))
            {
                if (TryReorderQueuesLocked()) { return; }
                DequeueLocked(waiter);
                LeftLocked(waiter.Entry);
                (victims ??= new()).Add(waiter);
            }
        }
    }

    /// <summary>
    /// Whether the owner's queued requests close a cycle: whether the owner is reachable in the
    /// wait-for graph from the owners it waits for.
    /// </summary>
    /// <remarks>
    /// The graph is read from the table as it stands: an owner waits for every other owner that
    /// holds, in a conflicting mode, a resource one of its queued requests is for, and for the
    /// owner of every conflicting request queued ahead of it
    /// (<see cref="CanGrantQueuedLocked"/>). PostgreSQL calls the second kind a soft edge and, before it
    /// aborts anyone, tries to rearrange the queue so that no cycle is left
    /// (<c>src/backend/storage/lmgr/deadlock.c:624-768</c>, <c>TopoSort</c>). This lock manager
    /// first tries consistent queue repair when a cycle is found; a hard held-lock
    /// cycle still aborts the requester. Ordinary acyclic queues preserve FIFO.
    /// </remarks>
    private bool ClosesCycleLocked(ulong owner)
    {
        var frontier = _searchFrontier;
        frontier.Clear();

        if (_waiting.TryGetValue(owner, out var queued))
        {
            foreach (var waiter in queued)
            {
                PushBlockersLocked(waiter, frontier);
            }
        }

        return ReachesLocked(owner);
    }

    // Depth-first search from the frontier, following each owner's current edges.
    private bool ReachesLocked(ulong target)
    {
        var frontier = _searchFrontier;
        var visited = _searchVisited;
        visited.Clear();

        try
        {
            while (frontier.Count > 0)
            {
                ulong current = frontier.Pop();

                if (current == target)
                {
                    return true;
                }

                if (!visited.Add(current) || !_waiting.TryGetValue(current, out var queued))
                {
                    continue;
                }

                foreach (var waiter in queued)
                {
                    PushBlockersLocked(waiter, frontier);
                }
            }

            return false;
        }
        finally
        {
            frontier.Clear();
            visited.Clear();
        }
    }

    // Called only after finding a cycle. Held-lock edges cannot be changed; queued
    // edges can. Build an owner DAG from hard edges, then retain FIFO edges greedily
    // whenever they do not close a cycle. A stable topological owner order supplies
    // consistent queue orders across every resource (one owner may wait on several).
    // No live queue changes until hard-edge acyclicity has been proved.
    private bool TryReorderQueuesLocked()
    {
        var blockers = new Dictionary<ulong, HashSet<ulong>>();
        var queues = new List<LockEntry>();
        foreach (var requests in _waiting.Values)
        {
            foreach (var waiter in requests)
            {
                if (ReferenceEquals(waiter.Entry.Waiters[0], waiter)) { queues.Add(waiter.Entry); }
                if (!blockers.TryGetValue(waiter.Owner, out var dependencies))
                {
                    dependencies = new();
                    blockers.Add(waiter.Owner, dependencies);
                }
                foreach (var (holder, held) in waiter.Entry.Holders)
                {
                    if (holder != waiter.Owner && Conflicts(held, waiter.Mode))
                    {
                        dependencies.Add(holder);
                        if (!blockers.ContainsKey(holder)) { blockers.Add(holder, new()); }
                    }
                }
            }
        }
        if (OrderOwners(blockers) is null) { return false; }

        foreach (var entry in queues)
        {
            var queue = entry.Waiters;
            for (int later = 1; later < queue.Count; later++)
            {
                var waiting = queue[later];
                var dependencies = blockers[waiting.Owner];
                for (int earlier = 0; earlier < later; earlier++)
                {
                    var ahead = queue[earlier];
                    if (ahead.Owner == waiting.Owner || !Conflicts(ahead.Mode, waiting.Mode) ||
                        dependencies.Contains(ahead.Owner)) { continue; }
                    if (!GraphReaches(blockers, ahead.Owner, waiting.Owner))
                    {
                        dependencies.Add(ahead.Owner);
                    }
                }
            }
        }
        var order = OrderOwners(blockers)!;
        foreach (var entry in queues)
        {
            var queue = entry.Waiters;
            bool changed = false;
            // Stable insertion sort keeps each owner's own requests in original order.
            for (int index = 1; index < queue.Count; index++)
            {
                var waiter = queue[index];
                int place = index;
                while (place > 0 && order[queue[place - 1].Owner] > order[waiter.Owner])
                {
                    queue[place] = queue[place - 1];
                    place--;
                }
                if (place != index) { queue[place] = waiter; changed = true; }
            }
            if (changed) { entry.OrderVersion++; ScheduleWakeLocked(entry); }
        }
        return true;
    }

    private static Dictionary<ulong, int>? OrderOwners(Dictionary<ulong, HashSet<ulong>> blockers)
    {
        var remaining = new Dictionary<ulong, int>(blockers.Count);
        var ready = new Queue<ulong>();
        foreach (var (owner, dependencies) in blockers)
        {
            remaining.Add(owner, dependencies.Count);
            if (dependencies.Count == 0) { ready.Enqueue(owner); }
        }
        var order = new Dictionary<ulong, int>(blockers.Count);
        while (ready.TryDequeue(out ulong resolved))
        {
            order.Add(resolved, order.Count);
            foreach (var (owner, dependencies) in blockers)
            {
                if (dependencies.Contains(resolved) && --remaining[owner] == 0)
                {
                    ready.Enqueue(owner);
                }
            }
        }
        return order.Count == blockers.Count ? order : null;
    }

    private bool GraphReaches(Dictionary<ulong, HashSet<ulong>> blockers, ulong start, ulong target)
    {
        var frontier = _searchFrontier;
        var visited = _searchVisited;
        frontier.Clear(); visited.Clear();
        frontier.Push(start);
        try
        {
            while (frontier.TryPop(out ulong owner))
            {
                if (owner == target) { return true; }
                if (!visited.Add(owner)) { continue; }
                foreach (ulong dependency in blockers[owner]) { frontier.Push(dependency); }
            }
            return false;
        }
        finally { frontier.Clear(); visited.Clear(); }
    }

    // Pushes the owners a queued request waits for, its edges: those whose grants conflict with
    // it, and those of the conflicting requests queued ahead of it. The same rule as
    // CanGrantQueuedLocked, or a cycle could hide behind an edge it misses.
    private static void PushBlockersLocked(Waiter waiter, Stack<ulong> frontier)
    {
        var entry = waiter.Entry;
        foreach (var (holder, held) in entry.Holders)
        {
            if (holder != waiter.Owner && Conflicts(held, waiter.Mode))
            {
                frontier.Push(holder);
            }
        }

        foreach (var ahead in entry.Waiters)
        {
            if (ReferenceEquals(ahead, waiter))
            {
                break;
            }

            if (ahead.Owner != waiter.Owner && Conflicts(ahead.Mode, waiter.Mode))
            {
                frontier.Push(ahead.Owner);
            }
        }
    }

    /// <summary>
    /// Writes <c>LockWaitBlocked</c> for a request that is still queued: the transactions it waits
    /// for, with the modes each holds or the mode each has queued ahead of it, and the requests
    /// each of those has queued in turn, with their own blockers. Read under the lock, written
    /// after it.
    /// </summary>
    private void ReportBlocked(Waiter waiter, long started)
    {
        string blockers;
        using (HoldAll())
        {
            if (!waiter.Entry.Waiters.Contains(waiter))
            {
                return;
            }

            var description = new StringBuilder();
            DescribeBlockersLocked(waiter, description, depth: 0);
            blockers = description.Length == 0 ? "none" : description.ToString();
        }

        TransactionEventSource.Log.LockWaitBlocked(_database, new TransactionSequence(waiter.Owner), waiter.Resource, waiter.Mode, started, blockers);
    }

    // The owners a request waits for (PushBlockersLocked): a holder as "<sequence>:<modes held>",
    // modes joined by '+'; the owner of a request queued ahead as "<sequence>:queued <mode>". At
    // the first level each is followed by what it waits for itself: "1:Exclusive waiting for Shared
    // on Entry:2 (2:Exclusive)". A cycle of two shows in full; each waiter of a longer chain
    // reports its own step. The report is bounded (MaxBlockersDescribed and the others), the rest
    // counted.
    private void DescribeBlockersLocked(Waiter waiter, StringBuilder description, int depth)
    {
        int limit = depth == 0 ? maxBlockersDescribed : maxNestedBlockersDescribed;
        int described = 0;
        int more = 0;

        foreach (var (holder, held) in waiter.Entry.Holders)
        {
            if (holder == waiter.Owner || !Conflicts(held, waiter.Mode))
            {
                continue;
            }

            if (described == limit)
            {
                more++;
                continue;
            }

            described++;
            AppendSeparator(description);
            description.Append(holder.ToString(CultureInfo.InvariantCulture)).Append(':');
            AppendModes(description, held);
            DescribeQueuedLocked(holder, description, depth);
        }

        foreach (var ahead in waiter.Entry.Waiters)
        {
            if (ReferenceEquals(ahead, waiter))
            {
                break;
            }

            if (ahead.Owner == waiter.Owner || !Conflicts(ahead.Mode, waiter.Mode))
            {
                continue;
            }

            if (described == limit)
            {
                more++;
                continue;
            }

            described++;
            AppendSeparator(description);
            description.Append(ahead.Owner.ToString(CultureInfo.InvariantCulture)).Append(":queued ").Append(ahead.Mode.ToString());
            DescribeQueuedLocked(ahead.Owner, description, depth);
        }

        AppendMore(description, more);
    }

    // At the first level, what a blocker has queued itself, each request with its own blockers.
    private void DescribeQueuedLocked(ulong blocker, StringBuilder description, int depth)
    {
        if (depth != 0 || !_waiting.TryGetValue(blocker, out var queued))
        {
            return;
        }

        int described = 0;
        foreach (var request in queued)
        {
            if (described == maxQueuedDescribed)
            {
                break;
            }

            described++;
            description.Append(" waiting for ").Append(request.Mode.ToString()).Append(" on ")
                .Append(TransactionEventSource.DescribeResource(request.Resource)).Append(" (");
            DescribeBlockersLocked(request, description, depth + 1);
            description.Append(')');
        }

        if (queued.Count > described)
        {
            description.Append(" and ").Append((queued.Count - described).ToString(CultureInfo.InvariantCulture)).Append(" more requests");
        }
    }

    private static void AppendSeparator(StringBuilder description)
    {
        if (description.Length != 0 && description[^1] != '(')
        {
            description.Append(", ");
        }
    }

    private static void AppendMore(StringBuilder description, int more)
    {
        if (more != 0)
        {
            AppendSeparator(description);
            description.Append("... (+").Append(more.ToString(CultureInfo.InvariantCulture)).Append(" more)");
        }
    }

    private static void AppendModes(StringBuilder description, byte held)
    {
        bool first = true;
        for (int mode = 0; mode < modeCount; mode++)
        {
            if ((held & (1 << mode)) == 0)
            {
                continue;
            }

            if (!first)
            {
                description.Append('+');
            }

            description.Append(((LockMode)mode).ToString());
            first = false;
        }
    }

    /// <summary>
    /// The one-shot timer that reports a wait still queued at the slow-lock-wait threshold
    /// (<see cref="ReportBlocked"/>). Created only while a listener takes the source's warnings, so
    /// a wait costs nothing more when nobody listens.
    /// </summary>
    [global::System.Diagnostics.DebuggerDisplay("BlockedWaitReport")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.LockManager.BlockedWaitReport.DebugView))]
    private sealed class BlockedWaitReport : IDisposable
    {
        private readonly LockManager _manager;
        private readonly Waiter _waiter;
        private readonly long _started;
        private readonly Timer _timer;

        private BlockedWaitReport(LockManager manager, Waiter waiter, long started, TimeSpan threshold)
        {
            _manager = manager;
            _waiter = waiter;
            _started = started;
            _timer = new Timer(static state => ((BlockedWaitReport)state!).Report(), this, threshold, Timeout.InfiniteTimeSpan);
        }

        // A timer's longest due time; a threshold past it (about 49 days) reports nothing.
        private const double longestDueMilliseconds = uint.MaxValue - 1;

        public static BlockedWaitReport? Arm(LockManager manager, Waiter waiter, long started)
        {
            if (!TransactionEventSource.Log.IsEnabled(EventLevel.Warning, EventKeywords.None))
            {
                return null;
            }

            double threshold = TransactionEventSource.Log.SlowLockWaitThresholdMilliseconds;
            return threshold <= longestDueMilliseconds
                ? new BlockedWaitReport(manager, waiter, started, TimeSpan.FromMilliseconds(threshold))
                : null;
        }

        public void Dispose() => _timer.Dispose();

        private void Report() => _manager.ReportBlocked(_waiter, _started);

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Transactions.LockManager.BlockedWaitReport value)
            {
                _ = value;
            }
        }
    }

    // A resource granted to an owner, with the place of its first grant among the owner's.
    private readonly record struct OwnedGrant(LockEntry Entry, ulong Stamp);

    // A grant that changed what its owner holds since it made a savepoint: the modes it held before,
    // none for a first grant, whose stamp it carries.
    private readonly record struct ScopeGrant(LockEntry Entry, byte Before, ulong Stamp);

    /// <summary>
    /// The entries of the resources that share a partition.
    /// </summary>
    private sealed class ResourcePartition
    {
        // A partition with more places than this gives memory back when most of them are free.
        private const int keptCapacity = 128;

        private static readonly LockEntryComparer _comparer = new();

        // An entry carries its resource, so the table needs no key beside it.
        private readonly HashSet<LockEntry> _table = new(_comparer);
        private readonly HashSet<LockEntry>.AlternateLookup<LockResource> _byResource;

        public ResourcePartition()
        {
            _byResource = _table.GetAlternateLookup<LockResource>();
        }

        public Lock Sync { get; } = new();

        public int Count => _table.Count;

        // The places of the table, used or free.
        public int Places => _table.EnsureCapacity(0);

        // A trim visits every place, so it waits until many entries have left since the last one.
        public bool HasManyFreePlaces => Places > keptCapacity && Count < Places / 8;

        public LockEntry? Find(LockResource resource) => _byResource.TryGetValue(resource, out var entry) ? entry : null;

        public LockEntry GetEntry(LockResource resource)
        {
            if (!_byResource.TryGetValue(resource, out var entry))
            {
                entry = new LockEntry(resource);
                _table.Add(entry);
            }

            return entry;
        }

        public void Remove(LockEntry entry) => _table.Remove(entry);

        public void Trim() => _table.TrimExcess();
    }

    /// <summary>
    /// The owners whose sequences share a partition.
    /// </summary>
    private sealed class OwnerPartition
    {
        // How many owners the partition lists. An end reads it without the lock, to learn that its
        // owner asked for nothing (MayOwn).
        public int Count;

        public Lock Sync { get; } = new();

        public Dictionary<ulong, LockOwner> Owners { get; } = new();

        /// <summary>
        /// Gets the owner's record, and lists the owner first when it has none.
        /// </summary>
        public LockOwner GetOwner(ulong owner)
        {
            ref var record = ref CollectionsMarshal.GetValueRefOrAddDefault(Owners, owner, out bool listed);

            if (!listed)
            {
                record = new LockOwner();
                Count++;

                // Pairs with the fence of an end, which writes the owner's state and then reads the
                // count (TransactionManager.TryEndReader): either that end sees this owner, or the
                // caller's check of its transaction after the grant sees the end.
                Interlocked.MemoryBarrier();
            }

            return record!;
        }

        /// <summary>
        /// Drops the owner with whatever record it has now.
        /// </summary>
        public bool Remove(ulong owner, [NotNullWhen(true)] out LockOwner? record)
        {
            if (!Owners.Remove(owner, out record))
            {
                return false;
            }

            Count--;
            return true;
        }

        /// <summary>
        /// Drops the owner, unless the record is no longer the owner's.
        /// </summary>
        public void Remove(ulong owner, LockOwner record)
        {
            if (Owners.TryGetValue(owner, out var listed) && ReferenceEquals(listed, record))
            {
                Owners.Remove(owner);
                Count--;
            }
        }
    }

    /// <summary>
    /// What an owner has in the table, from its first request or savepoint until its release. Guarded
    /// by its partition.
    /// </summary>
    /// <remarks>
    /// The release visits only the owner's entries instead of the whole table, which cost every
    /// transaction end time in proportion to every other transaction's locks and to the table's
    /// high-water mark (#1363 review). PostgreSQL's LockReleaseAll walks the backend's own lock table
    /// and proc-lock lists the same way (src/backend/storage/lmgr/lock.c:2338, :2377, :2511-2540).
    /// </remarks>
    private sealed class LockOwner
    {
        // The resources granted to the owner, in the order of their first grants. A re-grant or an
        // upgrade keeps the place, so a statement mark needs only the last stamp.
        public List<OwnedGrant> Grants { get; } = new();

        // The stamp of the owner's latest first grant. It never goes back while the owner is listed.
        public ulong Stamp { get; private set; }

        // The owner's requests under way: those queued, and those that hold every partition and
        // are neither granted nor queued yet. A request granted at once under one partition is not
        // counted, because its check of the owner and its note are one step.
        public int Pending { get; set; }

        // Whether the owner's transaction ended while its grants stay held: until its release ran
        // through them, or until the undo it still owes completed (AbandonPending). It gets nothing
        // new: see TryCountRequestLocked.
        public bool Abandoned { get; set; }

        // What each grant replaced since the owner's first savepoint, null without one.
        public List<ScopeGrant>? Changes { get; set; }

        /// <summary>
        /// Notes a grant that changes what the owner holds on the entry.
        /// </summary>
        /// <param name="entry">The resource's entry.</param>
        /// <param name="held">The modes the owner held there before, none for a first grant.</param>
        public void Note(LockEntry entry, byte held)
        {
            if (held == 0)
            {
                Grants.Add(new OwnedGrant(entry, ++Stamp));
            }

            Changes?.Add(new ScopeGrant(entry, held, held == 0 ? Stamp : 0));
        }

        /// <summary>
        /// Gets the resources first granted after the stamp.
        /// </summary>
        public OwnedGrant[] GrantsSince(ulong stamp) => [.. CollectionsMarshal.AsSpan(Grants)[CountUntil(stamp)..]];

        /// <summary>
        /// Takes the resources first granted after one stamp and until another off the owner's list.
        /// </summary>
        public void Drop(ulong after, ulong until)
        {
            int first = CountUntil(after);
            Grants.RemoveRange(first, CountUntil(until) - first);
        }

        // How many of the owner's resources were first granted until the stamp.
        private int CountUntil(ulong stamp)
        {
            int count = Grants.Count;

            while (count != 0 && Grants[count - 1].Stamp > stamp)
            {
                count--;
            }

            return count;
        }

        /// <summary>
        /// Drops the changes from the position on, whose grants were taken back, and the resources
        /// first granted by them.
        /// </summary>
        public void Forget(int position)
        {
            var changes = Changes!;

            for (int i = position; i < changes.Count; i++)
            {
                if (changes[i].Before == 0)
                {
                    Drop(changes[i].Stamp - 1, Stamp);
                    break;
                }
            }

            changes.RemoveRange(position, changes.Count - position);
        }
    }

    /// <summary>
    /// Holds every resource partition, taken in order, until it is disposed.
    /// </summary>
    [global::System.Diagnostics.DebuggerDisplay("TableHold")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.LockManager.TableHold.DebugView))]
    private readonly ref struct TableHold
    {
        private readonly ResourcePartition[] _partitions;

        public TableHold(ResourcePartition[] partitions)
        {
            _partitions = partitions;

            foreach (var partition in partitions)
            {
                partition.Sync.Enter();
            }
        }

        public void Dispose()
        {
            for (int i = _partitions.Length - 1; i >= 0; i--)
            {
                _partitions[i].Sync.Exit();
            }
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Transactions.LockManager.TableHold value)
            {
                _ = value;
            }
        }
    }


    /// <summary>
    /// Finds an entry by its resource.
    /// </summary>
    private sealed class LockEntryComparer : IEqualityComparer<LockEntry>, IAlternateEqualityComparer<LockResource, LockEntry>
    {
        public bool Equals(LockEntry? left, LockEntry? right) => ReferenceEquals(left, right);

        public int GetHashCode(LockEntry entry) => entry.Resource.GetHashCode();

        public bool Equals(LockResource resource, LockEntry entry) => entry.Resource == resource;

        public int GetHashCode(LockResource resource) => resource.GetHashCode();

        public LockEntry Create(LockResource resource) => new(resource);
    }

    /// <summary>
    /// A resource that is locked or that a request waits for: its holders and its queue.
    /// </summary>
    /// <remarks>
    /// A transaction that writes a million keys has a million entries, and nearly every one has one
    /// holder and never a queue. So the entry stores one holder in place. The list of further
    /// holders and the queue exist from the moment somebody needs them.
    /// </remarks>
    [global::System.Diagnostics.DebuggerDisplay("LockEntry")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.LockManager.LockEntry.DebugView))]
    private sealed class LockEntry
    {
        // The queue of every entry that has none. Nothing is ever added to it.
        private static readonly List<Waiter> _noWaiters = new();

        // The holder stored in place. It has no modes when nobody is, also beside further holders.
        private ulong _holder;
        private byte _modes;
        private Dictionary<ulong, byte>? _furtherHolders;
        private List<Waiter>? _waiters;

        public LockEntry(LockResource resource)
        {
            Resource = resource;
        }

        public LockResource Resource { get; }

        public bool IsHeld => _modes != 0 || _furtherHolders is { Count: > 0 };

        // Each holder with the modes granted to it, as a mask with bit (int)mode set for each mode.
        public HolderEnumerator Holders => new(_holder, _modes, _furtherHolders);

        // The queued requests, in the order they queued. Only Enqueue adds one.
        public List<Waiter> Waiters => _waiters ?? _noWaiters;

        public int OrderVersion { get; set; }

        // Whether the entry is on the wake list (WakeScheduledLocked).
        public bool WakeScheduled { get; set; }

        /// <summary>
        /// Gets the modes the owner holds, none when it is no holder.
        /// </summary>
        public byte GetModes(ulong owner)
        {
            if (_modes != 0 && _holder == owner)
            {
                return _modes;
            }

            return _furtherHolders is not null && _furtherHolders.TryGetValue(owner, out byte modes) ? modes : (byte)0;
        }

        /// <summary>
        /// Replaces the modes the owner holds.
        /// </summary>
        public void SetModes(ulong owner, byte modes)
        {
            bool isInPlace = _modes == 0 ? _furtherHolders?.ContainsKey(owner) != true : _holder == owner;

            if (isInPlace)
            {
                _holder = owner;
                _modes = modes;
            }
            else
            {
                (_furtherHolders ??= new())[owner] = modes;
            }
        }

        /// <summary>
        /// Takes the owner off the holders.
        /// </summary>
        /// <returns>False when the owner was no holder.</returns>
        public bool RemoveHolder(ulong owner)
        {
            if (_modes != 0 && _holder == owner)
            {
                _modes = 0;
                return true;
            }

            return _furtherHolders?.Remove(owner) == true;
        }

        public void Enqueue(Waiter waiter, int place) => (_waiters ??= new()).Insert(place, waiter);

        private sealed class DebugView
        {
            private readonly global::Assimalign.Cohesion.Database.Transactions.LockManager.LockEntry _target;

            public DebugView(global::Assimalign.Cohesion.Database.Transactions.LockManager.LockEntry value)
            {
                _target = value;
            }

            public global::Assimalign.Cohesion.Database.Transactions.LockResource Resource => _target.Resource;
            public bool IsHeld => _target.IsHeld;
            public int Queued => _target.Waiters.Count;
        }
    }

    /// <summary>
    /// Walks the holders of an entry: the one stored in place, then the further ones.
    /// </summary>
    [global::System.Diagnostics.DebuggerDisplay("HolderEnumerator")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.LockManager.HolderEnumerator.DebugView))]
    private struct HolderEnumerator
    {
        private readonly KeyValuePair<ulong, byte> _inPlace;
        private readonly bool _hasFurther;
        private Dictionary<ulong, byte>.Enumerator _further;
        private bool _isStarted;

        public HolderEnumerator(ulong holder, byte modes, Dictionary<ulong, byte>? furtherHolders)
        {
            _inPlace = new(holder, modes);

            if (furtherHolders is not null)
            {
                _hasFurther = true;
                _further = furtherHolders.GetEnumerator();
            }
        }

        public KeyValuePair<ulong, byte> Current { get; private set; }

        public readonly HolderEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            if (!_isStarted)
            {
                _isStarted = true;

                if (_inPlace.Value != 0)
                {
                    Current = _inPlace;
                    return true;
                }
            }

            if (!_hasFurther || !_further.MoveNext())
            {
                return false;
            }

            Current = _further.Current;
            return true;
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Transactions.LockManager.HolderEnumerator value)
            {
                Current = value.Current;
            }

            public KeyValuePair<ulong, byte> Current { get; }
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("LockTimeoutScope")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.LockManager.LockTimeoutScope.DebugView))]
    private sealed class LockTimeoutScope : IDisposable
    {
        private LockManager? _manager;
        private readonly TimeSpan _previous;

        internal LockTimeoutScope(LockManager manager, TimeSpan previous)
        {
            _manager = manager;
            _previous = previous;
        }

        public void Dispose()
        {
            var manager = Interlocked.Exchange(ref _manager, null);
            if (manager is not null) { manager._lockTimeout.Value = _previous; }
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Transactions.LockManager.LockTimeoutScope value)
            {
                _ = value;
            }
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("Waiter")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.LockManager.Waiter.DebugView))]
    private sealed class Waiter
    {
        private readonly LockManager _manager;

        public Waiter(LockManager manager, ulong owner, LockMode mode, LockEntry entry, CancellationToken callerToken)
        {
            _manager = manager;
            Owner = owner;
            Mode = mode;
            Entry = entry;
            CallerToken = callerToken;
        }

        public ulong Owner { get; }

        public LockMode Mode { get; }

        public LockResource Resource => Entry.Resource;

        // The entry the request is queued on. An entry with a queued request stays in the table,
        // so this is the table's entry for the resource for as long as the request is queued.
        public LockEntry Entry { get; }

        public CancellationToken CallerToken { get; }

        // Written only by the callback that removes this request with the table held, before completion.
        public string? CancellationOutcome { get; set; }

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // The wait's cancellation callback.
        public void Cancel(string outcome) => _manager.CancelWaiter(this, outcome);

        private sealed class DebugView
        {
            private readonly global::Assimalign.Cohesion.Database.Transactions.LockManager.Waiter _target;

            public DebugView(global::Assimalign.Cohesion.Database.Transactions.LockManager.Waiter value)
            {
                _target = value;
            }

            public ulong Owner => _target.Owner;
            public global::Assimalign.Cohesion.Database.Transactions.LockMode Mode => _target.Mode;
            public string? CancellationOutcome => _target.CancellationOutcome;
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Transactions.LockManager value)
        {
            _ = value;
        }
    }
}
