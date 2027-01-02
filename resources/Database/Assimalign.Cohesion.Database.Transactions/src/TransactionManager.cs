using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// Coordinates the transaction lifecycle for a database engine: assigns sequences,
/// maintains the active-transaction table snapshots are captured from, orders commits,
/// and drives the write-ahead rule through the transaction log. Locks release as a set
/// at completion; aborted writers are purged from the version store so snapshots never
/// consult them.
/// </summary>
/// <remarks>
/// <para>
/// One manager instance serves one logical database. A database's durable manager is the
/// one <see cref="TransactionCoordinator"/> composes over the database's storage and
/// journal (<see cref="TransactionCoordinator.Manager"/>); <see cref="Create(LockManager, VersionStore, Func{TransactionSequence})"/>
/// builds a standalone manager over an in-memory log. The type is sealed with an internal
/// constructor: there is one manager implementation, and nothing outside this assembly
/// substitutes it (<c>database-area.md</c>).
/// </para>
/// <para>
/// <b>A started rollback always ends its transaction (#1226).</b> Rollback observes
/// the caller's token only before it claims the context's end. From the claim on,
/// nothing the caller does and nothing that fails can leave the context active: the
/// undo and the abort record run with no token, a lost abort record is ignored, and
/// the context ends as <see cref="TransactionState.RolledBack"/> (an abort that a
/// failed commit forces ends it as <see cref="TransactionState.Faulted"/>).
/// </para>
/// <para>
/// What the end releases depends on the undo. When the writer's versions are undone,
/// the abort record is appended, the writer leaves the active table and its locks are
/// released, in that order. When the undo itself fails, the writer's versions are
/// still in the record space, so the writer stays in the active table (every snapshot
/// keeps treating it as in flight, which hides those versions) and keeps its locks,
/// and the abort record is not written (the journal keeps classifying the writer as
/// unproven). That deferred undo belongs to the manager, not to the caller: the
/// coordinator's version-purge pass (<see cref="TransactionCoordinator.RunVersionPurgePass"/>)
/// and <see cref="DisposeAsync"/> retry it and release the writer once it completes.
/// </para>
/// <para>
/// A writer's locks are released only when it leaves the active table, so the manager
/// tells an owner of the lock manager whether a release is still the manager's to make.
/// Its queued lock requests, by contrast, fail the
/// moment its transaction ends, deferred undo or not: the release fails them at
/// every other end (#1225), and a deferred end fails them without releasing a grant.
/// </para>
/// <para>
/// <b>Every end waits for the statement applies already running (#1225).</b> The
/// claim of the end also closes the context's apply admission (the coordinator's
/// statement apply), and the end then waits, without a token, for the
/// applies admitted before it, so a commit record follows every bracket stamped with
/// the sequence and an undo sees the writer's complete ledger. The state of an ended
/// transaction changes before its locks release, so an engine whose request is
/// granted after the release sees the end and gives the grant back.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("TransactionManager")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.TransactionManager.DebugView))]
public sealed class TransactionManager : IAsyncDisposable
{
    private static readonly string _errorTransactionManagerClaimEndFailure3 = ErrorMessages.TransactionManagerClaimEndFailure3;

    private static readonly string _errorTransactionManagerClaimEndFailure2 = ErrorMessages.TransactionManagerClaimEndFailure2;

    private static readonly string _errorTransactionManagerClaimEndFailure = ErrorMessages.TransactionManagerClaimEndFailure;

    private static readonly string _errorTransactionManagerEnterApplyFailure = ErrorMessages.TransactionManagerEnterApplyFailure;

    private static readonly string _errorTransactionManagerCommitAsyncFailure = ErrorMessages.TransactionManagerCommitAsyncFailure;
    private static readonly string _errorCommitAbortedByDisposal = ErrorMessages.CommitAbortedByDisposal;

    private readonly TransactionLog _log;
    private readonly LockManager _lockManager;
    private readonly VersionStore _versionStore;
    private readonly Func<TransactionSequence>? _sequenceAllocator;

    // The storage name the coordinator hands its manager, for the event source's database
    // payload; empty for a standalone manager.
    private readonly string _database;
    private readonly Dictionary<ulong, TransactionContext> _active = new();

    // The sequences of _active without the plain snapshot pins, which nobody tests for visibility:
    // what a snapshot copies.
    private readonly ActiveSequences _writers = new();

    // Whether a coordinator composed this manager. Its log records writers alone, so a transaction
    // that only read ends in one step (TryEndReader). The transactions the coordinator began are
    // listed as open until it finished their end. _finishing holds those of them that left _active:
    // the coordinator still hands their tombstones to the version store. Guarded by _sync.
    private readonly bool _coordinated;
    private readonly Dictionary<ulong, TransactionContext> _finishing = new();

    // Writers whose transaction ended but whose undo did not complete. Each one is still
    // in _active and still holds its locks.
    private readonly HashSet<ulong> _deferredUndo = new();

    // Serializes the retries of deferred undo, so two retries never undo one writer at once.
    private readonly SemaphoreSlim _undoRetryGate = new(1, 1);
    private readonly Lock _sync = new();

    // When the next retry of deferred undo is due (#1226 owner decision): about 100 ms after a
    // deferral, doubling after each failed retry up to the limit. Guarded by _sync.
    private readonly DeferredUndoBackoff _undoBackoff;
    private ulong _lastSequence;
    private bool _disposed;

    // Commits and rollbacks that claimed their context's end and have not returned yet,
    // guarded by _sync. Disposal waits for them, so the manager never reports a close
    // while an end still runs against the storage its owner is about to close.
    private int _runningEnds;
    private TaskCompletionSource? _endsDrained;

    internal TransactionManager(
        TransactionLog log,
        LockManager lockManager,
        VersionStore versionStore,
        Func<TransactionSequence>? sequenceAllocator = null,
        TimeProvider? time = null,
        string? database = null,
        bool coordinated = false)
    {
        _log = log;
        _lockManager = lockManager;
        _versionStore = versionStore;
        _sequenceAllocator = sequenceAllocator;
        _undoBackoff = new DeferredUndoBackoff(time ?? TimeProvider.System);
        _database = database ?? string.Empty;
        _coordinated = coordinated;
    }

    /// <summary>
    /// Creates a standalone transaction manager over an in-memory transaction log: the
    /// manager for embedded working state and tests, whose lifecycle records live only as
    /// long as the process.
    /// </summary>
    /// <param name="lockManager">The lock manager arbitrating write-write conflicts.</param>
    /// <param name="versionStore">The version store rows/documents resolve through.</param>
    /// <param name="sequenceAllocator">
    /// An optional external sequence allocator invoked (under the manager's begin
    /// lock) to assign each transaction's <see cref="TransactionSequence"/>. An
    /// engine that pairs manager transactions with storage-level transactions
    /// supplies the storage's allocator here so both layers share one monotonic
    /// sequence space — the journal then carries a single sequence namespace and
    /// recovery classification cannot be poisoned by cross-space collisions. When
    /// null, the manager assigns from its own private counter.
    /// </param>
    /// <returns>The transaction manager.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="lockManager"/> or <paramref name="versionStore"/> is null.</exception>
    /// <remarks>
    /// <para>
    /// A database's durable manager, whose lifecycle records ride the storage's write-ahead
    /// journal, is the one <see cref="TransactionCoordinator"/> composes
    /// (<see cref="TransactionCoordinator.Manager"/>).
    /// </para>
    /// <para>
    /// A rollback whose undo fails (<see cref="VersionStore.PurgeWriterAsync"/> throws)
    /// still ends its transaction, but the writer stays in the active table and keeps its
    /// locks until its undo completes, because its versions are still in the store (#1226).
    /// A manager created here has no version-purge pass to retry that undo: only its
    /// disposal does. Until then every writer that conflicts with the rolled-back one
    /// waits, and <see cref="OldestActive"/> stays at or below it.
    /// <see cref="TransactionCoordinator"/>, which composes a manager over a database's
    /// storage, retries the undo on every <see cref="TransactionCoordinator.RunVersionPurgePass"/>.
    /// </para>
    /// </remarks>
    public static TransactionManager Create(
        LockManager lockManager,
        VersionStore versionStore,
        Func<TransactionSequence>? sequenceAllocator = null)
    {
        ArgumentNullException.ThrowIfNull(lockManager);
        ArgumentNullException.ThrowIfNull(versionStore);

        return new TransactionManager(TransactionLog.CreateInMemory(), lockManager, versionStore, sequenceAllocator);
    }

    /// <summary>
    /// Creates a transaction manager over the specified transaction log: the journal-bound
    /// log, or a test's fault-injecting log.
    /// </summary>
    /// <param name="log">The transaction log enforcing the write-ahead rule.</param>
    /// <param name="lockManager">The lock manager arbitrating write-write conflicts.</param>
    /// <param name="versionStore">The version store rows/documents resolve through.</param>
    /// <param name="sequenceAllocator">An optional external sequence allocator (see the public overload).</param>
    /// <returns>The transaction manager.</returns>
    internal static TransactionManager Create(
        TransactionLog log,
        LockManager lockManager,
        VersionStore versionStore,
        Func<TransactionSequence>? sequenceAllocator = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(lockManager);
        ArgumentNullException.ThrowIfNull(versionStore);

        return new TransactionManager(log, lockManager, versionStore, sequenceAllocator);
    }

    /// <summary>
    /// Invoked, outside the manager's locks, whenever a rollback's undo is deferred, so the
    /// owner's version-purge worker can wake for the first retry instead of sleeping out its
    /// maintenance interval. The handler must not call back into the manager synchronously.
    /// </summary>
    internal Action? UndoDeferred { get; set; }

    /// <summary>
    /// Gets or sets the longest delay between two retries of deferred undo: the owner's
    /// maintenance interval. The first retry is due about 100 ms after a deferral, and each
    /// failed retry doubles the delay up to this limit.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    internal TimeSpan DeferredUndoRetryLimit
    {
        get
        {
            lock (_sync)
            {
                return _undoBackoff.Limit;
            }
        }
        set
        {
            lock (_sync)
            {
                _undoBackoff.Limit = value;
            }
        }
    }

    /// <summary>
    /// Gets or sets the delay before the first retry of a deferred undo (100 ms unless set).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    internal TimeSpan DeferredUndoRetryDelay
    {
        get
        {
            lock (_sync)
            {
                return _undoBackoff.Initial;
            }
        }
        set
        {
            lock (_sync)
            {
                _undoBackoff.Initial = value;
            }
        }
    }

    /// <summary>
    /// Gets the time until the next retry of deferred undo is due: zero when it is due now,
    /// null when no undo is deferred.
    /// </summary>
    internal TimeSpan? DeferredUndoRetryDueIn
    {
        get
        {
            lock (_sync)
            {
                return _deferredUndo.Count == 0 ? null : _undoBackoff.DueIn;
            }
        }
    }

    /// <summary>
    /// Retries deferred undo if its backoff says a retry is due (see
    /// <see cref="RetryDeferredUndoAsync"/>); otherwise does nothing.
    /// </summary>
    /// <param name="cancellationToken">Observed between writers only.</param>
    /// <returns>The number of versions and index entries the completed undos changed.</returns>
    internal ValueTask<long> RetryDeferredUndoIfDueAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_deferredUndo.Count == 0 || !_undoBackoff.IsDue)
            {
                return new ValueTask<long>(0L);
            }
        }

        return RetryDeferredUndoAsync(cancellationToken);
    }

    /// <summary>
    /// Gets the oldest transaction sequence still active, below which every version is decided.
    /// </summary>
    /// <remarks>
    /// This is not a safe prune bound on its own: a snapshot can hold a lower
    /// <see cref="TransactionSnapshot.Minimum"/> than every active sequence, because it was
    /// captured while an older transaction, since ended, was still in flight, and it must keep
    /// seeing the versions that transaction's tombstones would otherwise free. The version purge
    /// prunes below <see cref="PruneBound"/>.
    /// </remarks>
    public TransactionSequence OldestActive
    {
        get
        {
            lock (_sync)
            {
                if (_active.Count == 0)
                {
                    return new TransactionSequence(_lastSequence + 1);
                }

                ulong oldest = ulong.MaxValue;
                foreach (ulong sequence in _active.Keys)
                {
                    if (sequence < oldest)
                    {
                        oldest = sequence;
                    }
                }

                return new TransactionSequence(oldest);
            }
        }
    }

    /// <summary>
    /// Gets the bound below which no snapshot of an active transaction, and no future snapshot,
    /// can see a version: the lowest of every active transaction's sequence and the
    /// <see cref="TransactionSnapshot.Minimum"/> of every snapshot or serializable transaction's
    /// fixed snapshot, or the next sequence when none is active.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is computed under the lock that <see cref="BeginAsync"/> holds while it assigns a
    /// sequence, captures the snapshot and enters the active table, so it covers a transaction
    /// from the moment its snapshot exists. A bound that read only <see cref="OldestActive"/> and
    /// left the snapshot minimums to a later registration missed a transaction begun in between:
    /// a purge in that window reclaimed a version its snapshot still saw, and the version read as
    /// absent (#1342 review). A future snapshot's minimum is at or above the bound, because every
    /// sequence it can find in flight is active now or assigned later. PostgreSQL's horizon is the
    /// same minimum, over every backend's xid and xmin read under the proc-array lock
    /// (<c>src/backend/storage/ipc/procarray.c:1731-1750</c>, <c>ComputeXidHorizons</c>).
    /// </para>
    /// <para>
    /// A read-committed transaction adds only its sequence: its snapshot is captured afresh on
    /// every access, with a minimum no lower than the active sequences counted here, so between
    /// statements it holds the bound no further back than its own sequence, as a PostgreSQL backend
    /// resets its xmin once it holds no snapshot (<c>src/backend/utils/time/snapmgr.c:937-955</c>,
    /// <c>SnapshotResetXmin</c>). A read-committed statement that
    /// must keep its floor while older writers commit pins it with a snapshot transaction of its
    /// own, begun before it captures its statement snapshot (the Documents, Graph and Blob
    /// operations' statement views, Sql statements and KeyValuePair commands, #1363).
    /// </para>
    /// </remarks>
    internal TransactionSequence PruneBound => GetPruneBound(TransactionSequence.None);

    /// <summary>
    /// Gets <see cref="PruneBound"/> for a manager whose sequences start above <paramref name="floor"/>:
    /// an idle manager's bound is then the floor when it has assigned no higher sequence.
    /// </summary>
    /// <param name="floor">A sequence that no version stamped before this manager reaches.</param>
    internal TransactionSequence GetPruneBound(TransactionSequence floor)
    {
        lock (_sync)
        {
            var bound = new TransactionSequence(_lastSequence + 1);

            if (floor > bound)
            {
                bound = floor;
            }

            foreach (var (sequence, context) in _active)
            {
                if (sequence < bound.Value)
                {
                    bound = new TransactionSequence(sequence);
                }

                // The snapshot of the other levels is fixed at begin.
                if (context.IsolationLevel != IsolationLevel.ReadCommitted && context.BeginSnapshot.Minimum < bound)
                {
                    bound = context.BeginSnapshot.Minimum;
                }
            }

            // A statement can still read through a transaction that ended under it. One that only read
            // ends in one step and is in neither table afterwards.
            foreach (var context in _finishing.Values)
            {
                if (context.BeginSnapshot.Minimum < bound)
                {
                    bound = context.BeginSnapshot.Minimum;
                }
            }

            return bound;
        }
    }

    /// <summary>
    /// Begins a new transaction at the specified isolation level.
    /// </summary>
    /// <param name="isolationLevel">The isolation level for the transaction.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The context for the new transaction.</returns>
    /// <exception cref="ObjectDisposedException">The manager was disposed.</exception>
    public ValueTask<TransactionContext> BeginAsync(
        IsolationLevel isolationLevel = IsolationLevel.Snapshot,
        CancellationToken cancellationToken = default) =>
        BeginAsync(isolationLevel, TransactionContextKind.Transaction, isListed: false, cancellationToken);

    /// <summary>
    /// Begins a transaction the coordinator lists as open until it calls <see cref="Unlist"/>.
    /// </summary>
    internal ValueTask<TransactionContext> BeginListedAsync(
        IsolationLevel isolationLevel, TransactionContextKind kind, CancellationToken cancellationToken) =>
        BeginAsync(isolationLevel, kind, isListed: true, cancellationToken);

    internal TransactionContext ReplaceIsolationLevel(TransactionContext context, IsolationLevel isolationLevel)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (context.IsStatementView) { throw new ArgumentException(ErrorMessages.IsolationStatementView, nameof(context)); }
            if (context.IsSnapshotPin) { throw new ArgumentException(ErrorMessages.IsolationSnapshotPin, nameof(context)); }
            if (!ReferenceEquals(context.Manager, this) || !_active.TryGetValue(context.Sequence.Value, out var owned))
            { throw new TransactionAbortedException(ErrorMessages.IsolationContextUntracked); }
            if (!ReferenceEquals(context, owned))
            { throw new TransactionAbortedException(ErrorMessages.IsolationHandleStale); }
            if (context.IsolationLevel == IsolationLevel.ReadCommitted && isolationLevel != IsolationLevel.ReadCommitted)
            {
                // A pin registered before BEGIN has continuously protected its original floor.
                // A later pin cannot undo pruning. Check under the same lock as pin registration,
                // removal and PruneBound; the replacement itself protects this floor on release.
                bool pinned = false;
                foreach (var candidate in _active.Values)
                {
                    if (candidate.IsSnapshotPin && candidate.Sequence < context.Sequence &&
                        candidate.Snapshot.Minimum <= context.BeginSnapshot.Minimum)
                    { pinned = true; break; }
                }
                if (!pinned) { throw new ArgumentException(ErrorMessages.IsolationBeginPinRequired, nameof(context)); }
            }
            var replacement = context.ReplaceIsolationLevel(isolationLevel);
            _active[context.Sequence.Value] = replacement;
            return replacement;
        }
    }

    private async ValueTask<TransactionContext> BeginAsync(
        IsolationLevel isolationLevel, TransactionContextKind kind, bool isListed, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        TransactionContext context;

        lock (_sync)
        {
            // Checked again under this lock, which disposal holds while it sets its flag and
            // copies the active table, so no transaction begins after that copy and escapes
            // disposal's abort.
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Sequence assignment and active-table insertion are atomic under the
            // begin lock: a snapshot captured by any other transaction either sees
            // this sequence in the active set or was taken before it existed —
            // there is no window in which an in-flight writer reads as committed.
            // An external allocator (an engine sharing the storage sequence space)
            // is invoked inside the same lock for the same reason; sequences it
            // hands out to non-manager consumers never stamp row versions, so the
            // snapshot maximum below stays a correct visibility bound.
            // Lock order: this manager lock never waits on checkpoint/apply/log gates.
            // Storage's allocator is an Interlocked reservation, not a physical begin.
            ulong sequence = _sequenceAllocator is null
                ? ++_lastSequence
                : _sequenceAllocator().Value;

            if (sequence > _lastSequence)
            {
                _lastSequence = sequence;
            }

            var snapshot = CreateSnapshot(new TransactionSequence(sequence), _writers.Capture(), _lastSequence + 1);
            context = new TransactionContext(
                this, new TransactionSequence(sequence), isolationLevel, snapshot, kind, isListed);
            _active[sequence] = context;

            if (context.IsHiddenWhileActive)
            {
                _writers.Add(sequence);
            }

            if (isListed)
            {
                TransactionEventSource.Log.TransactionTracked(context);
            }

            if (_coordinated)
            {
                // The coordinator's log has no begin record to append: the first apply enrolls a writer.
                return context;
            }
        }

        try
        {
            await _log.AppendBeginAsync(context.Sequence, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_sync)
            {
                LeaveActiveLocked(context.Sequence);
            }

            throw;
        }

        return context;
    }

    // Deterministic seam after a draining commit observes compensation failure.
    internal Action? FailedCompensationDrained { get; set; }

    /// <summary>
    /// Commits the specified transaction. A writer returns only after its commit record is
    /// durable per the engine's durability policy; a read-only transaction writes no record
    /// and waits on no durable flush.
    /// </summary>
    /// <remarks>
    /// Await the task once. A caller that has to block sets
    /// <see cref="TransactionContext.BlockingCaller"/> before the call and blocks on
    /// <see cref="ValueTask.AsTask"/>.
    /// </remarks>
    /// <param name="context">The transaction to commit.</param>
    /// <param name="cancellationToken">
    /// Observed only before the end is claimed. Cancellation by then leaves the
    /// transaction active and untouched; after the claim, commit runs to completion.
    /// </param>
    /// <returns>A task that completes when the transaction's commit ends.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled before the commit started.</exception>
    /// <exception cref="TransactionAbortedException">
    /// Thrown when the transaction was aborted by conflict or deadlock resolution; when
    /// the commit record could not be written, in which case the transaction was
    /// rolled back and ends as <see cref="TransactionState.Faulted"/>; when manager disposal
    /// wins a failed-compensation drain and aborts the transaction; or, before the
    /// commit starts, when the transaction is not active or its commit or rollback is
    /// already running.
    /// </exception>
    /// <exception cref="TransactionCommitUnconfirmedException">
    /// The commit record was written but could not be made durable. The transaction ends as
    /// <see cref="TransactionState.Committed"/>, leaves the active table and releases its locks,
    /// but its outcome is unknown: a journal-bound log's storage is offline after the failed
    /// flush, and the reopen's recovery decides it.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The manager was disposed.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask CommitAsync(TransactionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (TryEndReader(context, TransactionState.Committed))
        {
            return;
        }

        var owned = ClaimEnd(context);

        try
        {
            // No statement applies once the end is claimed; one already applying finishes
            // first, so the commit record follows every bracket stamped with the sequence.
            await owned.WaitForAppliesAsync().ConfigureAwait(false);
            if (owned.HasFailedCompensation)
            {
                if (ReopenAfterFailedCompensation(owned))
                {
                    throw new TransactionUndoException("CK04009", ErrorMessages.PartialUndoPending);
                }
                await EndAbortedAsync(owned, TransactionState.Faulted).ConfigureAwait(false);
                throw AbortedByDisposal(owned);
            }

            try
            {
                // The write-ahead rule: the log returns only once the commit record is
                // durable. Only then does the transaction leave the active table — no
                // snapshot can observe it as committed before its record is on stable
                // storage.
                await _log.AppendCommitAsync(owned.Sequence, owned.BlockingCaller).ConfigureAwait(false);
            }
            catch (TransactionCommitUnconfirmedException)
            {
                // The commit record was written; only its flush failed. A written record
                // cannot be taken back: recovery reads the writer as committed whenever the
                // record reaches stable storage, and a checkpoint presumes it committed once
                // it retires that record. Undoing the writer now would be a lie the next crash
                // may expose, and an undo deferred to a retry would leave its versions for
                // recovery to read as committed. So the transaction ends as committed, and
                // the caller learns that its durability is unconfirmed.
                EndCommitted(owned);
                throw;
            }
            catch (Exception exception)
            {
                await EndAbortedAsync(owned, TransactionState.Faulted).ConfigureAwait(false);
                throw CommitRecordFailed(owned, exception);
            }

            EndCommitted(owned);
        }
        finally
        {
            ExitEnd();
        }
    }

    // Both commits arbitrate a failed drain with disposal under the same lock as ClaimEnd.
    internal bool ReopenAfterFailedCompensation(TransactionContext owned)
    {
        FailedCompensationDrained?.Invoke();
        lock (_sync)
        {
            // Disposal either sees the returned end claim or this commit
            // remains responsible for aborting the writer it is draining.
            if (_disposed) { return false; }
            owned.ReopenAfterFailedCompensation();
            return true;
        }
    }

    internal static TransactionAbortedException AbortedByDisposal(TransactionContext owned) =>
        new(string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorCommitAbortedByDisposal, owned.Sequence));

    internal TransactionAbortedException CommitRecordFailed(TransactionContext owned, Exception exception)
    {
        TransactionEventSource.Log.CommitRecordWriteFailed(_database, owned.Sequence, exception);
        return new TransactionAbortedException(
            string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorTransactionManagerCommitAsyncFailure, owned.Sequence), exception);
    }

    // No gate or storage lock is held. The engine may take its image lock below _sync.
    internal void PublishCommitted(TransactionContext context, Action publish)
    {
        try
        {
            lock (_sync)
            {
                // A fresh capture can otherwise reuse the published writer set without
                // taking _sync, even after the engine made its new image visible.
                _writers.Withdraw();
                try { publish(); }
                finally { LeaveActiveLocked(context.Sequence); }
            }
        }
        finally
        {
            ReleaseCommitted(context);
        }
    }

    /// <summary>
    /// Ends a context whose commit record is in the log: it leaves the active table, its
    /// state becomes <see cref="TransactionState.Committed"/>, and its locks are released.
    /// </summary>
    private void EndCommitted(TransactionContext context)
    {
        lock (_sync)
        {
            LeaveActiveLocked(context.Sequence);
        }

        ReleaseCommitted(context);
    }

    private void ReleaseCommitted(TransactionContext context)
    {
        // The state changes before the locks release: a request granted after the
        // release then sees an ended owner and must give the grant back (the engines'
        // post-grant check), and one granted before it is released here.
        context.State = TransactionState.Committed;
        _lockManager.ReleaseAllUnfiltered(context.Sequence);
    }

    /// <summary>
    /// Rolls back the specified transaction, undoing its effects.
    /// </summary>
    /// <param name="context">The transaction to roll back.</param>
    /// <param name="cancellationToken">
    /// Observed only before the rollback starts. A token canceled by then leaves the
    /// transaction active and untouched.
    /// </param>
    /// <remarks>
    /// The token is observed only before the rollback starts: a token canceled by
    /// then throws <see cref="OperationCanceledException"/> and leaves the
    /// transaction active and untouched. Once started, the rollback runs to
    /// completion, ends the transaction as <see cref="TransactionState.RolledBack"/> and
    /// throws nothing — a canceled token, a failed abort record and a failed undo all
    /// still end the transaction (see the class remarks). When the transaction's writes
    /// cannot be undone at once, the transaction still ends, but it keeps its locks, and
    /// every snapshot keeps treating it as in flight, until the manager completes the undo.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The token was canceled before the rollback started.</exception>
    /// <exception cref="TransactionAbortedException">
    /// Thrown before the rollback starts, when the transaction is not active or its
    /// commit or rollback is already running.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The manager was disposed.</exception>
    public async ValueTask RollbackAsync(TransactionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (TryEndReader(context, TransactionState.RolledBack))
        {
            return;
        }

        var owned = ClaimEnd(context, allowPendingUndo: true);

        try
        {
            await EndAbortedAsync(owned, TransactionState.RolledBack).ConfigureAwait(false);
        }
        finally
        {
            ExitEnd();
        }
    }

    internal Action? ApplyWaitingForUndoControl { get; set; }

    /// <summary>
    /// Admits one statement apply for the context's transaction, which must still be
    /// in the active table and not ending. Every admitted apply is paired with
    /// <see cref="TransactionContext.ExitApply"/>.
    /// </summary>
    /// <param name="context">The context the statement runs under, or a statement wrapper sharing its sequence.</param>
    /// <param name="cancellationToken">Cancels a wait for a memory-only undo control.</param>
    /// <returns>The manager's context for the transaction.</returns>
    /// <exception cref="TransactionAbortedException">The transaction has ended or its end has begun.</exception>
    /// <exception cref="TransactionUndoException">CK04009: partial undo is running or incomplete.</exception>
    /// <exception cref="OperationCanceledException">A wait for a memory-only undo control was canceled.</exception>
    /// <remarks>Waits for an admitted marker create or release; waiting statements block new controls.</remarks>
    internal TransactionContext EnterApply(TransactionContext context, CancellationToken cancellationToken = default, bool enrollWriter = true)
    {
        ArgumentNullException.ThrowIfNull(context);

        TransactionContext? owned;

        // By sequence, not by reference: engines hand statement wrappers (a
        // read-committed statement's fixed snapshot) that share the sequence.
        lock (_sync)
        {
            _active.TryGetValue(context.Sequence.Value, out owned);
        }

        // A writer whose undo is deferred is still in the active table, but its end was
        // claimed, so it is refused here like any other ended transaction.
        bool pendingUndo = false;
        if (owned is null || !owned.TryEnterApply(out pendingUndo, ApplyWaitingForUndoControl, cancellationToken))
        {
            if (pendingUndo)
            { throw new TransactionUndoException("CK04009", ErrorMessages.PartialUndoPending); }
            throw new TransactionAbortedException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorTransactionManagerEnterApplyFailure, context.Sequence));
        }

        try
        {
            if (enrollWriter) { _log.EnterWriter(owned.Sequence); }
            return owned;
        }
        catch
        {
            // A refused first begin must release admission too, or an end would wait forever.
            owned.ExitApply();
            throw;
        }
    }

    // Marker controls do not enroll a read-only transaction as a durable writer. Lock order:
    // manager _sync -> context end latch, before physical undo takes the apply gate. Neither monitor spans
    // storage/index I/O; the apply count protects lifecycle draining after both are released.
    internal TransactionContext EnterUndoControl(TransactionContext context, out bool undoWasPending, bool rollback = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ReferenceEquals(context.Manager, this) || !ReferenceEquals(context, context.Current) ||
                !_active.TryGetValue(context.Sequence.Value, out var owned) || !ReferenceEquals(context, owned))
            {
                throw new TransactionUndoException("CK04008", ErrorMessages.UndoContextInvalid);
            }

            if (!owned.TryEnterUndoControl(rollback, out undoWasPending))
            {
                throw new TransactionUndoException("CK04009", ErrorMessages.PartialUndoPending);
            }

            return owned;
        }
    }

    /// <summary>
    /// Disposes the manager.
    /// </summary>
    /// <remarks>
    /// Aborts every transaction still active, waits for every commit or rollback that
    /// had already started, then retries every deferred undo once. An undo that still
    /// fails is rethrown after everything else is done: its writer's versions remain in
    /// the record space without a commit record, and its writer stays in the active
    /// table, so the owner must not treat the close as clean. Only the next open's recovery can remove those versions, and only
    /// if the journal still classifies the writer then; the coordinator keeps it so.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        List<TransactionContext> remaining;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            // Every end claims under this lock (ClaimEnd), so each one either claimed before
            // this point, and is counted in _runningEnds, or sees the flag and is refused.
            _disposed = true;
            remaining = _active.Values.ToList();
        }

        foreach (var context in remaining)
        {
            // A context whose commit or rollback claimed its end first is ended by that
            // call, which the wait below covers; a deferred writer's end was claimed too.
            if (context.TryClaimEnd())
            {
                await EndAbortedAsync(context, TransactionState.Faulted).ConfigureAwait(false);
            }
        }

        Task drained;
        lock (_sync)
        {
            drained = _runningEnds == 0
                ? Task.CompletedTask
                : (_endsDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        await drained.ConfigureAwait(false);

        await _undoRetryGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RetryDeferredUndoCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _undoRetryGate.Release();
        }
    }

    /// <summary>
    /// Retries the undo of every writer whose transaction ended while its undo failed.
    /// Each writer whose undo now completes gets its abort record, leaves the active
    /// table and releases its locks; a writer whose undo fails again stays deferred.
    /// </summary>
    /// <param name="cancellationToken">
    /// Observed between writers only: a writer's undo, once started, runs to completion.
    /// </param>
    /// <returns>The number of versions and index entries the completed undos changed.</returns>
    /// <exception cref="ObjectDisposedException">The manager was disposed.</exception>
    /// <remarks>
    /// Every deferred writer is attempted. When any of them fails again, the first
    /// failure is rethrown after the pass; the others stay queued for the next pass.
    /// </remarks>
    internal async ValueTask<long> RetryDeferredUndoAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _undoRetryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RetryDeferredUndoCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _undoRetryGate.Release();
        }
    }

    /// <summary>
    /// Gets whether the specified writer's transaction ended with its undo deferred.
    /// </summary>
    /// <param name="writer">The writer's sequence.</param>
    /// <returns>True while the manager owns the writer's undo.</returns>
    internal bool IsUndoDeferred(ulong writer)
    {
        lock (_sync)
        {
            return _deferredUndo.Contains(writer);
        }
    }

    /// <summary>
    /// Gets the writers whose transaction ended while their undo did not complete.
    /// </summary>
    /// <returns>The sequences of the writers the manager still owns an undo for.</returns>
    internal ulong[] GetDeferredUndoWriters()
    {
        lock (_sync)
        {
            return [.. _deferredUndo];
        }
    }

    /// <summary>
    /// Gets whether the specified transaction is still in the active table: running, ending,
    /// or ended with its undo deferred.
    /// </summary>
    /// <param name="sequence">The transaction's sequence.</param>
    /// <returns>
    /// True while the manager still owes the transaction's lock release. The manager
    /// releases every lock of a transaction, including one granted after its end, at the
    /// moment the transaction leaves the active table.
    /// </returns>
    internal bool IsTracked(ulong sequence)
    {
        lock (_sync)
        {
            return _active.ContainsKey(sequence);
        }
    }

    /// <summary>
    /// Gets the transactions the coordinator lists as open: every one that is active, and every one
    /// that ended while the coordinator still finishes its end.
    /// </summary>
    internal List<TransactionContext> GetOpenContexts()
    {
        lock (_sync)
        {
            return GetOpenContextsLocked();
        }
    }

    /// <summary>
    /// Stops listing an ended transaction as open. Does nothing for one that is no longer listed.
    /// </summary>
    internal void Unlist(TransactionContext context)
    {
        // A transaction that only read left the list as it ended.
        if (!context.IsListed)
        {
            return;
        }

        lock (_sync)
        {
            UnlistLocked(context);
        }
    }

    /// <summary>
    /// Stops listing every transaction as open, for the coordinator's disposal, after this manager's.
    /// </summary>
    /// <returns>The transactions that were still listed.</returns>
    internal List<TransactionContext> UnlistAll()
    {
        lock (_sync)
        {
            var open = GetOpenContextsLocked();

            foreach (var context in open)
            {
                UnlistLocked(context);
            }

            return open;
        }
    }

    private List<TransactionContext> GetOpenContextsLocked()
    {
        var open = new List<TransactionContext>(_active.Count + _finishing.Count);

        foreach (var context in _active.Values)
        {
            // A writer whose undo is deferred stays active after the coordinator finished its end.
            if (context.IsListed)
            {
                open.Add(context);
            }
        }

        open.AddRange(_finishing.Values);
        return open;
    }

    // The flag decides, so a transaction leaves the current-transactions gauge once, whichever of its
    // end, the coordinator's disposal and a second end comes first.
    private void UnlistLocked(TransactionContext context)
    {
        if (context.IsListed)
        {
            context.IsListed = false;
            _finishing.Remove(context.Sequence.Value);
            TransactionEventSource.Log.TransactionUntracked(context);
        }
    }

    /// <summary>
    /// Captures a fresh snapshot for the specified owner: the writers in flight now.
    /// </summary>
    /// <remarks>
    /// Without the manager's lock when no writer began or ended since the last capture. A writer's
    /// begin and end withdraw what was published before they return, and before the end releases a
    /// lock, so a capture that follows either never sees the earlier state.
    /// </remarks>
    internal TransactionSnapshot CaptureSnapshot(TransactionSequence owner)
    {
        var writers = _writers.Published;

        if (writers is null)
        {
            lock (_sync)
            {
                writers = _writers.Publish(_lastSequence + 1);
            }
        }

        return CreateSnapshot(owner, writers.Sequences, writers.Next);
    }

    private static TransactionSnapshot CreateSnapshot(TransactionSequence owner, ulong[] active, ulong next)
    {
        ulong minimum = active.Length == 0 ? next : active[0];

        // The owner itself is in flight at capture time.
        if (owner.Value != 0 && owner.Value < minimum)
        {
            minimum = owner.Value;
        }

        return TransactionSnapshot.Capture(owner, new TransactionSequence(minimum), new TransactionSequence(next), active);
    }

    /// <summary>
    /// Ends a claimed context as aborted. Throws nothing and observes no token: this is
    /// the part of a rollback that, once started, always completes.
    /// </summary>
    internal async ValueTask EndAbortedAsync(TransactionContext context, TransactionState outcome)
    {
        var sequence = context.Sequence;

        // The undo must see the writer's complete ledger: no statement applies once the
        // end is claimed, and one already applying records its bracket before the purge
        // runs. Without this, a bracket landing after the purge stays stamped with a
        // sequence every snapshot then reads as committed (#1225). Idempotent for a
        // commit that already waited.
        await context.WaitForAppliesAsync().ConfigureAwait(false);

        try
        {
            await _versionStore.PurgeWriterAsync(sequence, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The versions are still in the record space. Releasing the writer now would
            // let every new snapshot read them as committed and let the next lock holder
            // build on them, so the writer stays in the active table with its locks, and
            // the manager owns the retry, which reports the failure if it recurs.
            // PostgreSQL likewise holds regular locks "till we finish aborting"
            // (xact.c:2873). The context ends before the writer is published to the
            // retry, so no retry can release a writer whose context still reads Active.
            context.State = outcome;

            lock (_sync)
            {
                _deferredUndo.Add(sequence.Value);

                // The writer holds its locks until the undo completes, so its retry runs on
                // its own short backoff rather than once per maintenance interval.
                _undoBackoff.OnDeferred();
            }

            // The transaction has ended even though its grants stay held: a request of
            // it still queued fails now, as the release at any other end fails it,
            // instead of waiting for a grant the ended transaction could only give back.
            AbandonPendingRequests(sequence);
            TransactionEventSource.Log.UndoDeferred(_database, sequence, exception);
            UndoDeferred?.Invoke();
            return;
        }

        context.State = outcome;
        await ReleaseUndoneAsync(sequence).ConfigureAwait(false);
    }

    /// <summary>
    /// Releases a writer whose undo completed: appends its abort record, removes it
    /// from the active table and releases its locks.
    /// </summary>
    private async ValueTask ReleaseUndoneAsync(TransactionSequence sequence)
    {
        try
        {
            await _log.AppendAbortAsync(sequence, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The abort record is advisory: recovery classifies every sequence without a
            // durable commit record as aborted (TransactionRecovery.Analyze), so a lost
            // abort record changes nothing. PostgreSQL does not even flush its abort
            // record, "since the default assumption after a crash would be that we
            // aborted, anyway" (xact.c:1825-1827). The loss is still reported: the failed
            // append is usually a journal fault the operator needs to see (plan D9).
            TransactionEventSource.Log.AbortRecordWriteFailed(_database, sequence, exception);
        }

        lock (_sync)
        {
            LeaveActiveLocked(sequence);
        }

        _lockManager.ReleaseAllUnfiltered(sequence);
    }

    /// <summary>
    /// Fails the writer's queued lock requests without releasing its grants: the end of
    /// a transaction whose undo is deferred.
    /// </summary>
    /// <remarks>
    /// The two halves of <see cref="LockManager.ReleaseAll"/> are split by an internal member
    /// of the lock manager; the public lock-manager surface has no such member, and none is
    /// added for this (owner direction of 2026-10-03). Since the lock manager became one sealed
    /// type (#1258), every manager has it; before, a lock manager other than the default one
    /// left a deferred writer's queued request queued.
    /// </remarks>
    private void AbandonPendingRequests(TransactionSequence sequence)
    {
        _lockManager.AbandonPending(sequence);
    }

    private async ValueTask<long> RetryDeferredUndoCoreAsync(CancellationToken cancellationToken)
    {
        ulong[] writers;
        lock (_sync)
        {
            writers = [.. _deferredUndo];
        }

        long total = 0;
        Exception? failure = null;

        foreach (ulong writer in writers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sequence = new TransactionSequence(writer);
            long undone;

            try
            {
                undone = await _versionStore.PurgeWriterAsync(sequence, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // Still deferred: the writer keeps its place in the active table and its locks.
                failure ??= exception;
                continue;
            }

            lock (_sync)
            {
                _deferredUndo.Remove(writer);
            }

            await ReleaseUndoneAsync(sequence).ConfigureAwait(false);
            TransactionEventSource.Log.DeferredUndoCompleted(_database, sequence, undone);
            total += undone;
        }

        lock (_sync)
        {
            if (_deferredUndo.Count == 0)
            {
                _undoBackoff.OnCleared();
            }
            else if (failure is not null)
            {
                _undoBackoff.OnRetryFailed();
            }
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return total;
    }

    /// <summary>
    /// Ends a transaction that has only read, under one take of the manager's lock: it wrote no
    /// version and has no record in the coordinator's log, so its place in the active table and the
    /// locks it may hold are all there is to give back.
    /// </summary>
    /// <param name="context">The transaction to end.</param>
    /// <param name="outcome">The state the transaction ends in.</param>
    /// <returns>
    /// False, with nothing changed, when the ordinary end must decide: the transaction did more than
    /// read, the end must be refused, or the manager is closing.
    /// </returns>
    /// <remarks>
    /// The transaction has ended when the manager's lock is left, so disposal has nothing to wait for:
    /// it either finds the transaction still active, or no longer finds it.
    /// </remarks>
    private bool TryEndReader(TransactionContext context, TransactionState outcome)
    {
        if (!_coordinated || context is null || context.IsStatementView ||
            !ReferenceEquals(context.Manager, this))
        {
            return false;
        }

        lock (_sync)
        {
            // Lock order: this lock precedes the context's end latch, as in ClaimEnd.
            if (_disposed || !context.TryEndReader(outcome))
            {
                return false;
            }

            UnlistLocked(context);
            LeaveActiveLocked(context.Sequence);
        }

        // The state changed before the locks release, as at every end. A lock request can still run at
        // this moment. Its owner count and this end's state are each written before a full fence and the
        // other is read after it, so either the request is seen here, or the engine's check after its
        // grant sees the ended transaction and gives the grant back.
        Interlocked.MemoryBarrier();

        if (_lockManager.MayOwn(context.Sequence))
        {
            _lockManager.ReleaseAllUnfiltered(context.Sequence);
        }

        return true;
    }

    /// <summary>
    /// Takes a transaction off the active table. One the coordinator lists as open stays listed until
    /// the coordinator finished its end (<see cref="Unlist"/>).
    /// </summary>
    private void LeaveActiveLocked(TransactionSequence sequence)
    {
        if (!_active.Remove(sequence.Value, out var context))
        {
            return;
        }

        if (context.IsHiddenWhileActive)
        {
            _writers.Remove(sequence.Value);
        }

        if (context.IsListed)
        {
            _finishing[sequence.Value] = context;
        }
    }

    /// <summary>
    /// Validates a context and claims its end for the caller. Every successful claim is
    /// paired with one <see cref="ExitEnd"/> when the end returns.
    /// </summary>
    internal TransactionContext ClaimEnd(TransactionContext context, bool allowPendingUndo = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // A statement view shares its transaction's sequence but is not the context this
        // manager began, so it cannot end the transaction.
        var owned = context;
        if (owned.IsStatementView || !ReferenceEquals(owned.Manager, this))
        {
            throw new TransactionAbortedException(_errorTransactionManagerClaimEndFailure);
        }

        lock (_sync)
        {
            // Lock order: the manager's _sync precedes the context's end latch in
            // TryClaimEnd. Release both before waiting for applies or touching the log
            // (whose append gate may be held by a checkpoint). Caller cancellation
            // stops before this claim and cannot interrupt the owned end afterward.
            // Disposal sets its flag under this lock: an end claimed here is counted before
            // disposal can look, so disposal waits for it.
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (owned.State != TransactionState.Active)
            {
                throw new TransactionAbortedException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorTransactionManagerClaimEndFailure2, owned.Sequence, owned.State));
            }

            if (!owned.TryClaimEnd(allowPendingUndo))
            {
                throw new TransactionAbortedException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorTransactionManagerClaimEndFailure3, owned.Sequence));
            }

            _runningEnds++;
        }

        return owned;
    }

    /// <summary>
    /// Marks a claimed end as returned, and wakes a disposal waiting for the last one.
    /// </summary>
    internal void ExitEnd()
    {
        TaskCompletionSource? drained = null;
        lock (_sync)
        {
            if (--_runningEnds == 0)
            {
                drained = _endsDrained;
                _endsDrained = null;
            }
        }

        drained?.TrySetResult();
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Transactions.TransactionManager value)
        {
            _ = value;
        }
    }
}
