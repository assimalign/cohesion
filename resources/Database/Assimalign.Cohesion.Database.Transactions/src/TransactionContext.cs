using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Transactions;

/// <summary>
/// The engine-internal state of one in-flight transaction: its identity, sequence,
/// isolation level, and visibility snapshot.
/// </summary>
/// <remarks>
/// <para>
/// Execution operators carry this context to storage, index, and catalog operations
/// so every read resolves through the same snapshot and every write is stamped with
/// the same sequence. It is the engine-side counterpart of the area root's public
/// <c>DatabaseTransaction</c> surface — named, not referenced: this package is a
/// child root the area root aggregates, so it speaks only its own vocabulary.
/// </para>
/// <para>
/// Under <see cref="IsolationLevel.ReadCommitted"/> the snapshot is re-captured on every
/// access (each statement reads it once); under snapshot and serializable isolation it is
/// fixed at begin. A statement that must make one visibility decision across several reads
/// pins it with <see cref="PinStatementSnapshot"/>.
/// </para>
/// <para>
/// The type is sealed, and only a <see cref="TransactionManager"/> creates one
/// (<see cref="TransactionManager.BeginAsync"/>): it is the most-consumed kernel contract, and
/// every call on it is direct.
/// </para>
/// <para>
/// The context carries one end flag with two jobs. It is the claim exactly one
/// commit, rollback or abort wins (#1226): the claim is the point after which a
/// rollback runs to completion whatever fails or is canceled, and it keeps a commit
/// from racing a rollback of the same writer. It is also the admission gate of the
/// context's statement applies (#1225): once the end is claimed, no further apply is
/// admitted, and the end waits for the applies already running. A rollback therefore
/// undoes a ledger no later bracket can add to, and no bracket stamped with the
/// sequence lands after the transaction ended (Neo4j stops a terminated
/// transaction's lock client the same way: it marks the client stopped, waits for the
/// operations in flight, then releases its locks,
/// <c>community/lock/.../forseti/ForsetiClient.java:578-593</c>).
/// </para>
/// <para>
/// One flag, not two, because the two jobs must agree: an end that won the claim but
/// still admitted applies would undo a ledger a later bracket extends, and an apply
/// refused by an end that lost the claim would fail a statement of a transaction
/// that is not ending.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("TransactionContext")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.TransactionContext.DebugView))]
public sealed class TransactionContext
{
    private const byte endingFlag = 1;
    private const byte partialUndoFlag = 2;
    private const byte undoControlFlag = 4;

    private readonly TransactionManager _manager;
    private readonly TransactionSnapshot _beginSnapshot;

    // The transaction's original lifecycle owner when this is a statement view or an isolation
    // replacement, null for the context the manager begins. The end flag, apply count and drain
    // signal below live on the transaction's own context only: a view forwards every member
    // that touches them, so one lock always guards one set of state.
    private readonly TransactionContext? _transaction;
    // Share the existing pin-kind byte: another boolean grows this hot context by eight
    // bytes after alignment, including every auto-commit context and statement pin.
    private readonly TransactionContextKind _kind;
    // A one-reference object occupies the same minimum object size as the original
    // monitor on x64. Lifecycle views already share this monitor.
    private readonly TransactionEndLatch _endSync;
    private TransactionState _state;
    private int _applying;
    private const int streamUnit = 1 << 16;
    private const int applyMask = streamUnit - 1;
    private const byte markedFlag = 8;
    private const byte liveScopesFlag = 16;
    private const byte appliedFlag = 32;
    private const byte blockingFlag = 64;
    // Reuse the former end boolean's byte. A second boolean grows every statement pin
    // by eight aligned bytes; lifecycle and pending-undo bits share this existing storage.
    private byte _admission;
    // Reuse the drain reference for the latest isolation replacement while no end waits.
    // A drain signal carries that reference in its Task.AsyncState and restores it on exit.
    // Ordinary contexts retain exactly the same field and allocation shape.
    private object? _drained;

    // The boxed external identity, made when somebody first asks for it: a random GUID costs a
    // system call, and an auto-commit read or a statement pin never shows its identity.
    private object? _id;

    // Whether the coordinator lists this transaction as open. Written under the manager's lock.
    private bool _listed;

    internal TransactionContext(
        TransactionManager manager,
        TransactionSequence sequence,
        IsolationLevel isolationLevel,
        TransactionSnapshot beginSnapshot,
        TransactionContextKind kind,
        bool isListed)
    {
        _manager = manager;
        _listed = isListed;
        _endSync = new TransactionEndLatch();
        Sequence = sequence;
        IsolationLevel = isolationLevel;
        _beginSnapshot = beginSnapshot;
        _kind = kind;
        _state = TransactionState.Active;
    }

    // An immutable statement view or isolation replacement sharing the original lifecycle.
    private TransactionContext(TransactionContext transaction, TransactionSnapshot snapshot,
        IsolationLevel isolationLevel, bool isStatementView)
    {
        _manager = transaction._manager;
        _transaction = transaction._transaction ?? transaction;
        _kind = (transaction._kind & ~TransactionContextKind.StatementView) |
            (isStatementView ? TransactionContextKind.StatementView : TransactionContextKind.Transaction);
        _endSync = transaction._endSync;
        Sequence = transaction.Sequence;
        IsolationLevel = isolationLevel;
        _beginSnapshot = snapshot;
    }

    /// <summary>
    /// Gets the manager that created this context, so a manager can reject a
    /// context begun on a different manager instance.
    /// </summary>
    internal TransactionManager Manager => _manager;

    /// <summary>
    /// Gets whether this context is a statement view (<see cref="PinStatementSnapshot"/>) rather
    /// than the context the manager began. A manager ends only its own contexts, never a view.
    /// </summary>
    internal bool IsStatementView => (_kind & TransactionContextKind.StatementView) != 0;

    /// <summary>
    /// Gets whether this context only holds a snapshot horizon. A visibility marker is a pin too.
    /// </summary>
    internal bool IsSnapshotPin => (_kind & TransactionContextKind.SnapshotPin) != 0;

    /// <summary>
    /// Gets whether a snapshot captured while the context is active must not see its sequence. True
    /// for all but the plain pins, whose sequences nobody tests.
    /// </summary>
    internal bool IsHiddenWhileActive =>
        (_kind & TransactionContextKind.VisibilityMarker) != TransactionContextKind.SnapshotPin;

    /// <summary>
    /// Gets or sets whether the coordinator lists the transaction as open: from its begin until the
    /// coordinator finished its end. Set under the manager's lock; every handle of the transaction
    /// shares it.
    /// </summary>
    internal bool IsListed
    {
        get => Volatile.Read(ref (_transaction ?? this)._listed);
        set => Volatile.Write(ref (_transaction ?? this)._listed, value);
    }

    internal TransactionSnapshot BeginSnapshot => _beginSnapshot;

    internal bool PartialUndoPending
    {
        get
        {
            if (_transaction is not null) { return _transaction.PartialUndoPending; }
            return (Volatile.Read(ref _admission) & partialUndoFlag) != 0;
        }
    }

    // Called under the manager lock, before physical undo takes the coordinator apply gate.
    // The control bit excludes later statements while memory-only controls run without that
    // gate. The apply count makes every end drain an admitted control.
    internal bool TryEnterUndoControl(bool rollback, out bool undoWasPending)
    {
        if (_transaction is not null) { return _transaction.TryEnterUndoControl(rollback, out undoWasPending); }
        lock (_endSync)
        {
            undoWasPending = (_admission & partialUndoFlag) != 0;
            if ((_admission & (endingFlag | undoControlFlag)) != 0 || (_applying & applyMask) != 0 || State != TransactionState.Active ||
                (!rollback && undoWasPending)) { return false; }
            _admission |= undoControlFlag;
            // Pair the control's store/load with the stream's interlocked registration.
            // Volatile reads alone do not forbid store buffering, including on ARM64.
            Thread.MemoryBarrier();
            if (HasOpenWriteStreams)
            {
                _admission = (byte)(_admission & ~undoControlFlag);
                throw new TransactionUndoException("CK04010", ErrorMessages.UndoOpenWriteStream);
            }
            if (rollback) { _admission |= partialUndoFlag; }
            IncrementApplyCount();
            return true;
        }
    }

    private void IncrementApplyCount()
    {
        // Called under _endSync. The database gate normally bounds low-word use to
        // one apply plus its control waiter; enforce the packed limit at this seam too.
        if ((Volatile.Read(ref _applying) & applyMask) == applyMask)
        { throw new TransactionUndoException("CK04009", ErrorMessages.PartialUndoPending); }
        Interlocked.Increment(ref _applying);
    }

    /// <summary>
    /// Gets or sets whether the caller is blocking on this transaction. Its statement
    /// admission and commit confirmation must then work without a pool continuation.
    /// Statement views share this setting with the owning transaction.
    /// </summary>
    public bool BlockingCaller
    {
        get => (Volatile.Read(ref (_transaction ?? this)._admission) & blockingFlag) != 0;
        set
        {
            var owner = _transaction ?? this;
            lock (_endSync)
            {
                owner._admission = value
                    ? (byte)(owner._admission | blockingFlag)
                    : (byte)(owner._admission & ~blockingFlag);
            }
        }
    }

    internal bool HasOpenWriteStreams => (Volatile.Read(ref (_transaction ?? this)._applying) & ~applyMask) != 0;
    internal bool HadUndoMarkers => (Volatile.Read(ref (_transaction ?? this)._admission) & markedFlag) != 0;
    // Ledger and lock-table monitors are released before this lifecycle latch. The
    // admitted control keeps its apply count until this bit and its ledger agree.
    internal void MarkUndoScopes(bool active = true)
    {
        lock (_endSync)
        {
            var owner = _transaction ?? this;
            owner._admission = active
                ? (byte)(owner._admission | markedFlag | liveScopesFlag)
                : (byte)(owner._admission & ~liveScopesFlag);
        }
    }

    internal void BeginWriteStream()
    {
        var owner = _transaction ?? this;
        while (true)
        {
            int before = Volatile.Read(ref owner._applying);
            if ((before & ~applyMask) == unchecked((int)0xffff0000))
            {
                if ((Volatile.Read(ref owner._admission) & endingFlag) != 0 || owner.State != TransactionState.Active)
                { throw new TransactionAbortedException(ErrorMessages.IsolationTransactionEnding); }
                throw new TransactionUndoException("CK04011", ErrorMessages.WriteStreamLimitExceeded);
            }
            if (Interlocked.CompareExchange(ref owner._applying, unchecked(before + streamUnit), before) == before) { break; }
        }
        // Lock-free handshake with control admission: either control sees this count,
        // or this registration sees its flag. Model sessions serialize stream/control work.
        if ((Volatile.Read(ref owner._admission) & (endingFlag | partialUndoFlag | undoControlFlag)) != 0 || owner.State != TransactionState.Active)
        {
            owner.EndWriteStream();
            if ((Volatile.Read(ref owner._admission) & endingFlag) != 0 || owner.State != TransactionState.Active)
            { throw new TransactionAbortedException(ErrorMessages.IsolationTransactionEnding); }
            throw new TransactionUndoException("CK04009", ErrorMessages.PartialUndoPending);
        }
    }

    internal void EndWriteStream()
    {
        var owner = _transaction ?? this;
        while (true)
        {
            int before = Volatile.Read(ref owner._applying);
            if ((before & ~applyMask) == 0)
            { throw new InvalidOperationException(ErrorMessages.WriteStreamNotRegistered); }
            if (Interlocked.CompareExchange(ref owner._applying, unchecked(before - streamUnit), before) == before) { return; }
        }
    }

    internal void MarkPartialUndoPending()
    {
        var owner = _transaction ?? this;
        lock (_endSync) { owner._admission |= partialUndoFlag; }
    }

    // A commit may have claimed the end while its admitted statement was still running.
    // Compensation can fail during that drain. Return the claim to the active writer so
    // it can retry undo; ordinary commits add no latch acquisition.
    internal bool HasFailedCompensation => (Volatile.Read(ref (_transaction ?? this)._admission) & partialUndoFlag) != 0;

    internal void ReopenAfterFailedCompensation()
    {
        var owner = _transaction ?? this;
        lock (_endSync) { owner._admission = (byte)(owner._admission & ~endingFlag); }
    }

    internal void CompletePartialUndo()
    {
        if (_transaction is not null) { _transaction.CompletePartialUndo(); return; }
        lock (_endSync) { _admission = (byte)(_admission & ~partialUndoFlag); }
    }

    /// <summary>Gets the exact current lifecycle handle issued for this transaction, or null for a snapshot pin.</summary>
    /// <remarks>Earlier isolation handles and statement views resolve to the same current handle.
    /// Identity is independent of transaction state; this property acquires no monitor.</remarks>
    public TransactionContext? Current
    {
        get
        {
            if (IsSnapshotPin) { return null; }
            var owner = _transaction ?? this;
            var state = Volatile.Read(ref owner._drained);
            return state as TransactionContext ?? (state as TaskCompletionSource)?.Task.AsyncState as TransactionContext ?? owner;
        }
    }

    /// <summary>
    /// Gets the external identity of the transaction.
    /// </summary>
    /// <remarks>
    /// The identity is made on the first read, and every handle of the transaction returns the same one.
    /// </remarks>
    public TransactionId Id
    {
        get
        {
            var owner = _transaction ?? this;

            if (Volatile.Read(ref owner._id) is not TransactionId id)
            {
                object created = TransactionId.NewId();
                id = (TransactionId)(Interlocked.CompareExchange(ref owner._id, created, null) ?? created);
            }

            return id;
        }
    }

    /// <summary>
    /// Gets the MVCC ordering sequence assigned to the transaction.
    /// </summary>
    public TransactionSequence Sequence { get; }

    /// <summary>
    /// Gets the isolation level the transaction runs under.
    /// </summary>
    public IsolationLevel IsolationLevel { get; }

    /// <summary>
    /// Gets the current state of the transaction. A statement view reports the state of the
    /// transaction it was pinned from.
    /// </summary>
    public TransactionState State
    {
        get => _transaction is null ? _state : _transaction.State;
        internal set
        {
            if (_transaction is null)
            {
                _state = value;
                if (value != TransactionState.Active) { _endSync.BeforeCommit = null; }
            }
            else { _transaction.State = value; }
        }
    }

    /// <summary>
    /// Gets the visibility snapshot reads resolve through. Under
    /// <see cref="IsolationLevel.ReadCommitted"/> the snapshot is refreshed per
    /// statement; under snapshot and serializable isolation it is fixed at begin. A statement
    /// view's snapshot is the one fixed when it was pinned.
    /// </summary>
    public TransactionSnapshot Snapshot =>
        !IsStatementView && IsolationLevel == IsolationLevel.ReadCommitted && State == TransactionState.Active
            ? _manager.CaptureSnapshot(Sequence)
            : _beginSnapshot;

    /// <summary>Gets or sets the model validation run by the transaction owner before kernel commit.</summary>
    /// <remarks>The owner serializes registration and statements with its commit admission. A failure
    /// rolls back the transaction. Validation may acquire transaction-duration locks and observes the
    /// caller's cancellation token until the kernel commit starts. An isolation replacement shares
    /// the registration and transaction end releases it.</remarks>
    public Func<CancellationToken, ValueTask>? BeforeCommit
    {
        get => _endSync.BeforeCommit;
        set => _endSync.BeforeCommit = value;
    }

    /// <summary>
    /// Captures current committed visibility plus this transaction's own writes for a
    /// lock-protected integrity check, independently of ordinary statement isolation.
    /// </summary>
    /// <returns>The current committed snapshot owned by this transaction.</returns>
    public TransactionSnapshot CaptureCommittedSnapshot() => _manager.CaptureSnapshot(Sequence);

    /// <summary>
    /// Pins the transaction's current snapshot for one statement: returns a view that shares
    /// <see cref="Id"/>, <see cref="Sequence"/>, <see cref="IsolationLevel"/> and
    /// <see cref="State"/> with the transaction and whose <see cref="Snapshot"/> is fixed at the
    /// moment of this call.
    /// </summary>
    /// <returns>The statement view.</returns>
    /// <remarks>
    /// <para>
    /// One read-committed statement gets one visibility decision, including every metadata
    /// lookup and all the content it streams: the view keeps the snapshot a refreshing
    /// read-committed context would re-capture on every access. Physical brackets and record
    /// stamps use the view as they use the transaction, because they key by
    /// <see cref="Sequence"/>, which the view shares (the coordinator pairs statement brackets by
    /// sequence). Commit and rollback take the transaction's own context; a manager refuses a
    /// view. Pinning a view pins the same snapshot again.
    /// </para>
    /// <para>
    /// Documents, Graph and Blob each used to wrap the context in an identical private decorator
    /// for this; the decorators were deleted when the context became a sealed type (plan §6.1).
    /// </para>
    /// </remarks>
    public TransactionContext PinStatementSnapshot() => new(this, Snapshot, IsolationLevel, isStatementView: true);

    /// <summary>
    /// Pins what is committed by now, whatever the isolation level: for a statement that begins again after a write
    /// conflict, or for a write once it holds its locks. Otherwise the view is the one of <see cref="PinStatementSnapshot"/>.
    /// </summary>
    /// <returns>The statement view.</returns>
    /// <remarks>
    /// The begin snapshot of a snapshot or serializable transaction stays its horizon, so nothing the newer view can
    /// see is pruned. A read-committed transaction has no such horizon: its statement keeps a snapshot pin
    /// (<see cref="TransactionCoordinator.BeginSnapshotPinAsync"/>) until it ends. Where the snapshot is fixed at
    /// begin, take this view only while no result of an earlier read of the transaction has left the engine.
    /// </remarks>
    public TransactionContext PinCommittedSnapshot() => new(this, CaptureCommittedSnapshot(), IsolationLevel, isStatementView: true);

    // The manager holds its registration lock before this lifecycle latch, as for ClaimEnd.
    // Replacement preserves the original begin snapshot and shares end/apply state with every
    // earlier handle. Neither lock spans storage, an engine lock wait, or a coordinator lock.
    internal TransactionContext ReplaceIsolationLevel(IsolationLevel isolationLevel)
    {
        lock (_endSync)
        {
            var owner = _transaction ?? this;
            if ((owner._admission & endingFlag) != 0 || State != TransactionState.Active)
            { throw new TransactionAbortedException(ErrorMessages.IsolationTransactionEnding); }
            if ((owner._applying & applyMask) != 0)
            { throw new TransactionAbortedException(ErrorMessages.IsolationStatementRunning); }
            if ((owner._admission & partialUndoFlag) != 0)
            { throw new TransactionUndoException("CK04009", ErrorMessages.PartialUndoPending); }
            // Marker completion sets this bit before dropping its apply count, under
            // this same latch. A replacement sees either that count or the live scope.
            if ((owner._admission & liveScopesFlag) != 0)
            { throw new ArgumentException(ErrorMessages.IsolationSavepointActive, "context"); }
            var replacement = new TransactionContext(this, _beginSnapshot, isolationLevel, isStatementView: false);
            // Existing manager -> context latch order publishes the exact current reference.
            Volatile.Write(ref owner._drained, replacement);
            return replacement;
        }
    }

    /// <summary>
    /// Claims the end of this context for one commit, rollback or abort. Exactly
    /// one caller wins; from the claim on, no statement apply is admitted. The
    /// winner awaits <see cref="WaitForAppliesAsync"/> before it touches the
    /// writer's versions or log records.
    /// </summary>
    /// <returns>True for the one caller that claimed the end.</returns>
    internal bool TryClaimEnd(bool allowPendingUndo = true)
    {
        if (_transaction is not null)
        {
            return _transaction.TryClaimEnd(allowPendingUndo);
        }

        lock (_endSync)
        {
            if (!allowPendingUndo && (_admission & partialUndoFlag) != 0)
            { throw new TransactionUndoException("CK04009", ErrorMessages.PartialUndoPending); }
            if ((_admission & endingFlag) != 0)
            {
                return false;
            }

            _admission |= endingFlag;
            // Ending supersedes the retry fence. Clear it under this existing latch, even
            // when whole undo will be deferred; no new lock is added to ordinary ends.
            _admission = (byte)(_admission & ~partialUndoFlag);
            if ((_admission & undoControlFlag) != 0) { Monitor.PulseAll(_endSync); }
            return true;
        }
    }

    /// <summary>
    /// Gets whether a statement applied under the transaction or a savepoint was made in it. Only then
    /// can it have undo entries, lifecycle records or savepoint state that its end must complete.
    /// </summary>
    internal bool HadEffects => (Volatile.Read(ref (_transaction ?? this)._admission) & (appliedFlag | markedFlag)) != 0;

    /// <summary>
    /// Claims the end of a transaction that has only read, and ends it at once. Called under the
    /// manager's lock, which precedes this latch as in <see cref="TryClaimEnd"/>.
    /// </summary>
    /// <param name="outcome">The state the transaction ends in.</param>
    /// <returns>
    /// False, with nothing changed, when the transaction is not active, another end has begun, a
    /// statement applied or is applying, or a savepoint was made.
    /// </returns>
    internal bool TryEndReader(TransactionState outcome)
    {
        if (_transaction is not null)
        {
            return _transaction.TryEndReader(outcome);
        }

        lock (_endSync)
        {
            // An apply sets its bit before it runs, so no apply is running when no bit is set.
            if ((_admission & ~blockingFlag) != 0 || State != TransactionState.Active)
            {
                return false;
            }

            _admission = endingFlag;
            State = outcome;
            return true;
        }
    }

    /// <summary>
    /// Admits one statement apply, unless the context's end is claimed or it is no longer active.
    /// Every admitted apply is paired with <see cref="ExitApply"/>.
    /// </summary>
    /// <returns>True when the apply may run.</returns>
    internal bool TryEnterApply() => TryEnterApply(out _);

    internal bool TryEnterApply(out bool pendingUndo, Action? waitingForUndoControl = null,
        CancellationToken cancellationToken = default)
    {
        if (_transaction is not null)
        {
            return _transaction.TryEnterApply(out pendingUndo, waitingForUndoControl, cancellationToken);
        }

        lock (_endSync)
        {
            while (true)
            {
                // Decide the refusal under the same latch as admission. An end always
                // wins over a pending retry, including a deferred writer still in _active.
                pendingUndo = false;
                if ((_admission & endingFlag) != 0 || State != TransactionState.Active) { return false; }
                pendingUndo = (_admission & partialUndoFlag) != 0;
                if (pendingUndo) { return false; }
                if ((_admission & undoControlFlag) == 0) { break; }

                // Create/release are short, memory-only controls and never need the apply
                // gate held by this waiter. Recheck end/pending after every wake-up.
                // Count the waiter before releasing the latch: back-to-back controls
                // must yield to a statement that already waited for one.
                IncrementApplyCount();
                try
                {
                    waitingForUndoControl?.Invoke();
                    while ((_admission & undoControlFlag) != 0 &&
                        (_admission & endingFlag) == 0 && State == TransactionState.Active)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // Only memory-control contention polls; ordinary applies retain
                        // their existing allocation and cancellation-check cost.
                        Monitor.Wait(_endSync, 50);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch
                {
                    ExitApply();
                    throw;
                }
                // The latch stays held from dropping the wait count through admission.
                ExitApply();
            }

            IncrementApplyCount();
            _admission |= appliedFlag;
            return true;
        }
    }

    /// <summary>
    /// Ends one admitted statement apply and wakes an end waiting for the last one.
    /// </summary>
    internal void ExitApply(bool undoControl = false)
    {
        if (_transaction is not null)
        {
            _transaction.ExitApply(undoControl);
            return;
        }

        TaskCompletionSource? drained = null;

        lock (_endSync)
        {
            if (undoControl)
            {
                _admission = (byte)(_admission & ~undoControlFlag);
                Monitor.PulseAll(_endSync);
            }
            if ((Interlocked.Decrement(ref _applying) & applyMask) == 0 && _drained is TaskCompletionSource signal)
            {
                drained = signal;
                Volatile.Write(ref _drained, signal.Task.AsyncState);
            }
        }

        drained?.TrySetResult();
    }

    /// <summary>
    /// Waits for every statement apply admitted before the end was claimed. Called by
    /// the end's claimant only, after <see cref="TryClaimEnd"/>; idempotent.
    /// </summary>
    /// <returns>A task that completes when no apply of the context is running.</returns>
    /// <remarks>
    /// The wait observes no token. It drains statements, memory-only controls and admitted
    /// rollback-to operations. A rollback-to retains admission while building its lookup
    /// and waiting uncancellably for the database apply gate, so a root end can wait behind
    /// another writer's statement. Inside a physical apply, model lock waits are forbidden.
    /// </remarks>
    internal Task WaitForAppliesAsync()
    {
        if (_transaction is not null)
        {
            return _transaction.WaitForAppliesAsync();
        }

        lock (_endSync)
        {
            if ((_applying & applyMask) == 0)
            {
                return Task.CompletedTask;
            }

            if (_drained is not TaskCompletionSource signal)
            {
                signal = new TaskCompletionSource(_drained, TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _drained, signal);
            }
            return signal.Task;
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Transactions.TransactionContext _target;

        public DebugView(global::Assimalign.Cohesion.Database.Transactions.TransactionContext value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Transactions.TransactionId Id => _target.Id;
        public global::Assimalign.Cohesion.Database.Transactions.TransactionSequence Sequence => _target.Sequence;
        public global::Assimalign.Cohesion.Database.Transactions.IsolationLevel IsolationLevel => _target.IsolationLevel;
        public global::Assimalign.Cohesion.Database.Transactions.TransactionState State => _target.State;
        public bool BlockingCaller => _target.BlockingCaller;
    }
}
