using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// The per-database MVCC composition (area DESIGN §3.8): one
/// <see cref="TransactionManager"/> + <see cref="LockManager"/> +
/// <see cref="RecordSpaceVersionStore"/> over the database's data storage,
/// with the manager's transaction log bound to the storage's write-ahead
/// journal. The coordinator owns the sequence-space unification (the manager
/// allocates from the storage's counter, so the journal carries one sequence
/// namespace), the per-statement physical brackets and their apply gate, the
/// pairing seam (<see cref="TryGetStorageTransaction"/> resolves a context's
/// current statement bracket; each engine wraps it in the index manager's
/// <c>TransactionSource</c> delegate), and the checkpoint interlock that keeps
/// prefix retirement classification-safe while logical transactions are in flight.
/// </summary>
/// <remarks>
/// <para>
/// Scope decision: one coordinator (and therefore one manager, lock manager,
/// and version store) <b>per database</b>, not per engine — the journal-bound
/// transaction log, recovery analysis, and the prune bound are all properties
/// of one database's journal and record space, and a per-engine manager would
/// couple unrelated databases' snapshot horizons.
/// </para>
/// <para>
/// <b>The bracket model (§3.8).</b> Each statement opens a physical WAL bracket
/// under the apply gate and commits it without waiting for durability, releasing
/// its page locks at statement end. The logical commit may carry a final bracket
/// under the transaction sequence. Its commit record covers the earlier
/// statement brackets through journal ordering. The gate serializes physical
/// changes per database. Model locks acquired <em>before</em> the gate arbitrate
/// conflicts, avoiding cycles between page and row waits. A failed bracket
/// restores its pages. Transaction rollback uses the version store's ledger
/// to undo the writer's stamps, and crash recovery scrubs unproven writers
/// from the record space at open.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("TransactionCoordinator")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.TransactionCoordinator.DebugView))]
public sealed class TransactionCoordinator : IAsyncDisposable
{
    private const int versionsPerVisit = 65_536;
    private const int pagesPerVisit = 256;

    private readonly Storage _storage;
    private readonly StorageJournal _journal;
    private readonly TransactionRecordSpace _records;
    private readonly TransactionManager _manager;
    private readonly LockManager _lockManager;
    private readonly RecordSpaceVersionStore _versionStore;
    private readonly GatedJournalLog _log;
    private readonly TransactionCheckpointInterlock _applyGate;
    private readonly Func<TransactionSequence, CancellationToken, ValueTask<long>>? _indexPruner;

    // The default tracks apply and partial undo. A coordinator that opts in uses
    // revocable ownership for these operations and its other writer scopes.
    private readonly AsyncLocal<bool> _insideApply = new();

    /// <summary>
    /// Gets or initializes whether this coordinator guards independent raw writers on its storage.
    /// </summary>
    /// <remarks>
    /// Set per coordinator at construction. The default is false. Both settings detect
    /// statement apply, partial undo and the thread holding a raw scope. Enabling the
    /// guard also marks logical end, undo, pruning, recovery and checkpoints so a flow
    /// carrying an active marker cannot wait for this storage's gate. SQL enables it.
    /// A raw writer entering through <see cref="TransactionCheckpointInterlock.EnterIndependent"/>
    /// always marks its own flow. See <see cref="TransactionCheckpointInterlock.Enter"/>
    /// for the two ways a participating helper can share admission.
    /// </remarks>
    public bool GuardIndependentWrites { get; init; }

    private bool IsApplying => GuardIndependentWrites ? _applyGate.IsApplying : _insideApply.Value;

    private TransactionCheckpointInterlock.Ownership? BeginApplyScope()
    {
        if (GuardIndependentWrites) { return _applyGate.MarkOwnership(apply: true); }
        _insideApply.Value = true;
        return null;
    }

    private void EndApplyScope(TransactionCheckpointInterlock.Ownership? ownership)
    {
        if (GuardIndependentWrites) { ownership?.Dispose(); }
        else { _insideApply.Value = false; }
    }

    private readonly Dictionary<ulong, StorageTransaction> _statementBrackets = new();
    private readonly object _sync = new();
    private TransactionSequence _recoveredSequenceFloor;

    /// <summary>
    /// Creates the MVCC composition for one database's storage and stamped record space.
    /// </summary>
    /// <param name="storage">The storage owning physical brackets and the sequence allocator.</param>
    /// <param name="journal">The same storage's write-ahead journal.</param>
    /// <param name="records">The engine's record access and location encoding.</param>
    /// <remarks>
    /// The caller retains ownership of storage and journal. On reopen, attach model
    /// indexes, call <see cref="AnalyzeAndScrub"/>, scrub those indexes with its plan,
    /// and call <see cref="CompleteRecovery"/> before admitting any sessions.
    /// </remarks>
    /// <exception cref="ArgumentNullException">A required dependency is null.</exception>
    /// <exception cref="InvalidOperationException">Another live coordinator is bound to the storage.</exception>
    public TransactionCoordinator(Storage storage, StorageJournal journal, TransactionRecordSpace records)
        : this(storage, journal, records, TimeProvider.System)
    {
    }

    /// <summary>
    /// Creates the composition with index maintenance run under its apply gate, and with temporary
    /// files for the undo of large transactions.
    /// </summary>
    /// <param name="storage">The storage owning physical brackets and sequence allocation.</param>
    /// <param name="journal">The same storage's journal.</param>
    /// <param name="records">The model's stamped record access.</param>
    /// <param name="indexPruner">Prunes a bounded index batch below the supplied safe horizon, or null for a
    /// model without such indexes.</param>
    /// <param name="undoSpace">The engine's temporary space, or null to keep every undo ledger in memory. The
    /// engine disposes it after this coordinator.</param>
    /// <param name="undoLedgerLimit">Maximum undo bytes per transaction, in memory and in temporary files. Null
    /// leaves the limit to the quota and the free-space floor of <paramref name="undoSpace"/>, or without a space
    /// to a quarter of the available memory, at least 64 MiB and at most 10 GiB.</param>
    /// <param name="undoMemoryLimit">Undo bytes per transaction that stay in memory when there is a temporary
    /// space. Null uses 64 MiB.</param>
    /// <exception cref="ArgumentOutOfRangeException">A supplied limit is not positive.</exception>
    /// <exception cref="ArgumentNullException">A required dependency is null.</exception>
    /// <exception cref="InvalidOperationException">Another live coordinator is bound to the storage.</exception>
    public TransactionCoordinator(Storage storage, StorageJournal journal, TransactionRecordSpace records,
        Func<TransactionSequence, CancellationToken, ValueTask<long>>? indexPruner,
        StorageTempSpace? undoSpace = null, long? undoLedgerLimit = null, int? undoMemoryLimit = null)
        : this(storage, journal, records, TimeProvider.System, indexPruner, undoSpace, undoLedgerLimit, undoMemoryLimit)
    {
    }

    /// <summary>
    /// Creates the composition with the clock the deferred-undo retry schedule reads (tests).
    /// </summary>
    internal TransactionCoordinator(Storage storage, StorageJournal journal, TransactionRecordSpace records, TimeProvider time)
        : this(storage, journal, records, time, null)
    {
    }

    private TransactionCoordinator(Storage storage, StorageJournal journal, TransactionRecordSpace records, TimeProvider time,
        Func<TransactionSequence, CancellationToken, ValueTask<long>>? indexPruner,
        StorageTempSpace? undoSpace = null, long? undoLedgerLimit = null, int? undoMemoryLimit = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(records);
        if (undoLedgerLimit is <= 0) { throw new ArgumentOutOfRangeException(nameof(undoLedgerLimit)); }
        if (undoMemoryLimit is <= 0) { throw new ArgumentOutOfRangeException(nameof(undoMemoryLimit)); }
        _storage = storage;
        _journal = journal;
        _records = records;
        _indexPruner = indexPruner;

        // Fully qualified: the coordinator's LockManager property shadows the
        // type name inside this scope.
        var locks = new Transactions.LockManager();
        _applyGate = TransactionCheckpointInterlock.ForStorage(storage);
        _versionStore = new RecordSpaceVersionStore(storage, records, _applyGate,
            new UndoLedgerBudget(undoSpace, undoLedgerLimit, undoMemoryLimit));
        _log = new GatedJournalLog(this);

        // The manager over the gated journal log: the statement apply admits a bracket
        // only for a context the manager still holds open, and the version-purge pass
        // drives its deferred-undo retry. It releases a transaction's locks through the
        // lock manager's unfiltered release; engine code shares the same lock manager in
        // its engine mode, whose release-all leaves a tracked transaction to the manager
        // and which refuses a request that would wait inside a statement apply (see
        // LockManager). Both learn the storage's name here, for their diagnostics only.
        string database = storage.Name;
        _manager = new TransactionManager(
            _log,
            locks,
            _versionStore,
            ReserveSequence,
            time,
            database,
            coordinated: true);
        locks.EnterEngineMode(_manager.IsTracked, () => IsApplying, database);
        _lockManager = locks;
        // Publish callbacks only after every field they can observe is initialized.
        _applyGate.ConfigureCheckpoint(this, () => _log.CheckpointUnderGate(_storage), () => IsApplying);
    }

    /// <summary>
    /// Test hook: invoked under the lifecycle append gate just before the storage
    /// checkpoint, with the writers the checkpoint lists; it may block or throw.
    /// </summary>
    /// <remarks>
    /// Null unless a test of this assembly sets it (<c>InternalsVisibleTo</c>). It stands where
    /// a Transactions.Tests storage double used to intercept the checkpoint through the
    /// removed <c>IStorage</c> contract (#1257): <see cref="Storage.BeginCheckpoint(ReadOnlySpan{long}, long)"/>
    /// is non-virtual, so the call that makes it carries the hook (<c>database-area.md</c>,
    /// "Test doubles"). A throw fails the checkpoint as a storage failure there would.
    /// </remarks>
    internal Action<long[]>? BeforeCheckpoint { get; set; }

    /// <summary>
    /// Test hook: invoked after the manager's sequence allocator reserved a sequence from the
    /// storage, under the manager's begin lock and before the begin record's append.
    /// </summary>
    /// <remarks>
    /// Null unless a test of this assembly sets it. It replaces the interception of the
    /// non-virtual <see cref="Storage.ReserveTransactionSequence"/> through <c>IStorage</c> (#1257).
    /// </remarks>
    internal Action? SequenceReserved { get; set; }

    /// <summary>
    /// Test hook: awaited after the manager registered a transaction and before its begin returns,
    /// with no lock held. Null unless this assembly's tests pause a begin across disposal.
    /// </summary>
    internal Func<TransactionContext, ValueTask>? BeforeBeginReturnsAsync { get; set; }

    /// <summary>
    /// Test hook: invoked with a transaction's sequence just before its abort record is
    /// appended; a throw rejects the record, as a failed journal append would.
    /// </summary>
    /// <remarks>
    /// Null unless a test of this assembly sets it. It replaces a journal double that decorated
    /// the removed <c>IStorageJournal</c> contract (#1257). Since #1252 a real append fails only on
    /// an offline journal, which also refuses everything after it, so this is the only way to
    /// exercise a lost abort record on a storage that stays online.
    /// </remarks>
    internal Action<long>? BeforeAbortRecord { get; set; }

    /// <summary>
    /// Invoked by tests with the writer sequence under the lifecycle monitor just
    /// before the commit record is appended. A throw rejects the commit.
    /// </summary>
    internal Action<long>? BeforeCommitRecord { get; set; }

    // The manager's sequence allocator: the storage's counter, so the journal carries one
    // sequence namespace.
    private TransactionSequence ReserveSequence()
    {
        var sequence = new TransactionSequence((ulong)_storage.ReserveTransactionSequence());
        SequenceReserved?.Invoke();
        return sequence;
    }

    /// <summary>
    /// Gets or sets the longest delay between two retries of a deferred undo; engines set it to
    /// their maintenance interval (60 seconds unless set).
    /// </summary>
    /// <remarks>
    /// A rolled-back writer whose undo failed keeps its locks until a retry completes the undo
    /// (#1226), so the retry runs on its own backoff: due about 100 ms after the deferral, then
    /// doubling after each failed retry up to this limit, and starting over with every new
    /// deferral. Before the owner decision of 2026-10-04 each retry waited a whole maintenance
    /// interval, which held every conflicting writer for 60 seconds per failed attempt.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public TimeSpan DeferredUndoRetryLimit
    {
        get => _manager.DeferredUndoRetryLimit;
        set => _manager.DeferredUndoRetryLimit = value;
    }

    /// <summary>
    /// Gets or sets the delay before the first retry of a deferred undo: 100 ms unless set, and
    /// never more than <see cref="DeferredUndoRetryLimit"/>. Each failed retry doubles it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public TimeSpan DeferredUndoRetryDelay
    {
        get => _manager.DeferredUndoRetryDelay;
        set => _manager.DeferredUndoRetryDelay = value;
    }

    /// <summary>
    /// Gets or sets the hook invoked when a rollback's undo is deferred, so the engine's
    /// version-purge worker wakes for the first retry. Invoked outside the coordinator's locks;
    /// it should only signal.
    /// </summary>
    public Action? OnUndoDeferred
    {
        get => _manager.UndoDeferred;
        set => _manager.UndoDeferred = value;
    }

    /// <summary>
    /// Gets the time until the next retry of a deferred undo is due: zero when it is due now,
    /// null when no undo is deferred. The version-purge worker sleeps no longer than this.
    /// </summary>
    public TimeSpan? NextDeferredUndoRetry => _manager.DeferredUndoRetryDueIn;

    /// <summary>
    /// Retries every deferred undo when the retry backoff says one is due
    /// (<see cref="NextDeferredUndoRetry"/>), and does nothing otherwise. Each writer whose undo
    /// now completes gets its abort record, leaves the active table and releases its locks.
    /// </summary>
    /// <param name="cancellationToken">Observed between writers; a started undo runs to completion.</param>
    /// <returns>The number of versions and index entries the completed undos changed.</returns>
    /// <exception cref="ObjectDisposedException">The coordinator was disposed.</exception>
    /// <remarks>
    /// A retry that fails again doubles the delay and rethrows the first failure, after every
    /// deferred writer was attempted; the writers still deferred wait for the next retry.
    /// </remarks>
    public long RetryDeferredUndo(CancellationToken cancellationToken)
        => _manager.RetryDeferredUndoIfDueAsync(cancellationToken).AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// Gets whether the storage this coordinator composes went offline after a failed durable
    /// flush (#1243): nothing more may be written to it, and only a reopen brings it back.
    /// </summary>
    public bool IsStorageOffline => _storage.IsOffline;

    /// <summary>
    /// Ends every wait for a lock of this database because its storage went offline, and fails
    /// every wait that would start from then on: each fails with
    /// <see cref="TransactionAbortedException"/> whose inner exception is
    /// <paramref name="cause"/>, which an engine translates into its coded offline refusal. A
    /// request the lock table can grant at once is still granted; the storage refuses the work.
    /// </summary>
    /// <param name="cause">The error that took the storage offline.</param>
    /// <exception cref="ArgumentNullException"><paramref name="cause"/> is null.</exception>
    /// <remarks>
    /// <para>
    /// An offline database undoes nothing: a transaction that was writing when the storage went
    /// offline keeps its locks until the reopen, whose recovery aborts it, because releasing them
    /// without the undo would let the next holder build on versions that were never undone (the
    /// deferred-undo rule of #1226). A request queued behind such a transaction would therefore
    /// wait for a release that never comes, and only the reopen ended it (#1268 review). An engine
    /// calls this from its storage's <c>Storage.OnOffline</c> hook. Idempotent: the first cause is
    /// kept. The waits are failed asynchronously, so a hook that runs under storage locks does no
    /// lock-table work there.
    /// </para>
    /// <para>
    /// Neo4j's lock client ends the waits of a terminated transaction the same way, by failing
    /// them instead of letting them wait for a grant
    /// (<c>community/lock/src/main/java/org/neo4j/kernel/impl/locking/forseti/ForsetiClient.java:1081-1085</c>).
    /// </para>
    /// </remarks>
    public void AbandonLockWaits(StorageOfflineException cause) => _lockManager.Abandon(cause);

    /// <summary>
    /// Gets the transaction manager sessions begin their contexts on.
    /// </summary>
    public TransactionManager Manager => _manager;

    /// <summary>
    /// Gets the lock manager arbitrating the engine's write conflicts.
    /// </summary>
    /// <remarks>
    /// The manager owns the release of every transaction it manages: it releases a
    /// transaction's locks, as a set, at the moment the transaction leaves its active
    /// table. <see cref="LockManager.ReleaseAll"/> called through this property for a
    /// transaction the manager still tracks therefore releases nothing; the manager's own
    /// release, which follows, covers every grant the transaction holds by then, including
    /// one an operation of the transaction obtained after it ended. That is what keeps a
    /// rolled-back writer whose undo is deferred holding its locks (#1226): an engine's
    /// clean-up of a late grant cannot hand the next writer a lock over versions the undo
    /// has not removed yet. For a transaction the manager no longer tracks, the call
    /// releases as usual. The engine mode does not change which requests fail: when a
    /// transaction ends, the manager fails the requests it still has queued (#1225), at its
    /// release or, for a rollback whose undo is deferred, at the end itself, while the grants
    /// stay. It is the same lock manager the transaction manager holds, in the engine mode this
    /// coordinator installs (<see cref="Transactions.LockManager"/>, plan §6.2); until #1258 it
    /// was a private decorator over it.
    /// </remarks>
    public LockManager LockManager => _lockManager;

    /// <summary>
    /// Gets the version store: the ledger over the record space that makes
    /// logical undo and version pruning executable.
    /// </summary>
    public RecordSpaceVersionStore VersionStore => _versionStore;

    /// <summary>
    /// Gets the number of statement brackets currently applying (test
    /// observability; zero whenever no statement is mid-apply).
    /// </summary>
    public int PairedTransactionCount
    {
        get
        {
            lock (_sync)
            {
                return _statementBrackets.Count;
            }
        }
    }

    /// <summary>
    /// Gets the currently open transaction contexts, snapshot pins included.
    /// </summary>
    public IReadOnlyList<TransactionContext> GetOpenContexts() => _manager.GetOpenContexts();

    /// <summary>
    /// Resolves the context's current statement bracket for model index and catalog mutations.
    /// </summary>
    /// <param name="context">The logical transaction whose statement is applying.</param>
    /// <param name="transaction">The current bracket, or null when no statement is applying.</param>
    /// <returns>True when the context has a registered statement bracket.</returns>
    /// <remarks>
    /// An engine adapts this method to its storage-transaction pairing contract and
    /// supplies its own exception vocabulary when a bracket is missing.
    /// </remarks>
    public bool TryGetStorageTransaction(TransactionContext context, [NotNullWhen(true)] out StorageTransaction? transaction)
    {
        ArgumentNullException.ThrowIfNull(context);

        lock (_sync)
        {
            return _statementBrackets.TryGetValue(context.Sequence.Value, out transaction);
        }
    }

    /// <summary>
    /// Begins a logical transaction: the manager assigns the sequence from the
    /// storage's counter (one namespace) without appending a journal record.
    /// The first admitted statement apply enrolls it as a writer, appending its
    /// logical begin record before opening the physical bracket. Physical brackets
    /// are per statement — see the class remarks.
    /// </summary>
    /// <param name="isolationLevel">The isolation level the transaction runs under.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The transaction context.</returns>
    public ValueTask<TransactionContext> BeginAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default) =>
        BeginAsync(isolationLevel, TransactionContextKind.Transaction, cancellationToken);

    /// <summary>Replaces an unused transaction's isolation context, preserving its identity and begin snapshot.</summary>
    /// <param name="context">The current context, with no statement applies running.</param>
    /// <param name="isolationLevel">The new isolation level.</param>
    /// <returns>The replacement context. Earlier handles share its lifecycle.</returns>
    /// <exception cref="ArgumentNullException">The context is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The level is undefined.</exception>
    /// <exception cref="ArgumentException">The context is a statement view or snapshot pin, has live savepoint tokens, or a change from READ COMMITTED to fixed visibility has no active begin-time snapshot pin.</exception>
    /// <exception cref="TransactionAbortedException">The context is stale, untracked, ending or has a running statement apply.</exception>
    /// <exception cref="ObjectDisposedException">The manager was disposed.</exception>
    /// <remarks>
    /// The caller excludes data statements and transaction ends, and retains a begin-time snapshot
    /// pin while READ COMMITTED remains configurable. The manager enforces that a pin registered
    /// before the transaction still protects its begin floor when selecting fixed visibility. It protects historical versions if the
    /// caller subsequently selects Snapshot. Release it after configuration or at transaction end.
    /// No engine locks are acquired.
    /// </remarks>
    public TransactionContext ReplaceIsolationLevel(TransactionContext context, IsolationLevel isolationLevel)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (isolationLevel is not (IsolationLevel.Snapshot or IsolationLevel.ReadCommitted or IsolationLevel.Serializable))
        { throw new ArgumentOutOfRangeException(nameof(isolationLevel)); }
        var replacement = _manager.ReplaceIsolationLevel(context, isolationLevel);
        if (context.IsolationLevel != isolationLevel)
        { TransactionEventSource.Log.TransactionIsolationChanged(_storage, replacement); }
        return replacement;
    }

    /// <summary>
    /// Begins a snapshot pin that holds the version-pruning horizon for one statement.
    /// It remains registered for pruning, but contributes no current-transactions gauge or transaction
    /// begin, commit or rollback rate and writes no Verbose transaction lifecycle events.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The pin context, to release through <see cref="RollbackAsync"/> when the statement ends.</returns>
    /// <remarks>
    /// Begin the pin before capturing the statement snapshot. The pin uses the same manager
    /// registration and end paths as a snapshot transaction, including disposal and cancellation.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The transaction manager or storage was disposed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public ValueTask<TransactionContext> BeginSnapshotPinAsync(CancellationToken cancellationToken = default) =>
        BeginAsync(IsolationLevel.Snapshot, TransactionContextKind.SnapshotPin, cancellationToken);

    /// <summary>
    /// Begins a snapshot pin whose sequence marks a moment for the visibility checks of other
    /// sessions: a snapshot captured before the marker ended does not see its sequence, and one
    /// captured afterwards does.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The marker's context, to release through <see cref="RollbackAsync"/>.</returns>
    /// <remarks>
    /// Publish a change under the marker's sequence, then end the marker. A session decides with
    /// <see cref="TransactionSnapshot.IsVisible"/> whether its snapshot predates the change. The
    /// sequence of a pin from <see cref="BeginSnapshotPinAsync"/> answers no such question, because
    /// snapshots do not record that the pin was active. In all else the marker is a snapshot pin.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The transaction manager or storage was disposed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public ValueTask<TransactionContext> BeginVisibilityMarkerAsync(CancellationToken cancellationToken = default) =>
        BeginAsync(IsolationLevel.Snapshot, TransactionContextKind.VisibilityMarker, cancellationToken);

    private async ValueTask<TransactionContext> BeginAsync(
        IsolationLevel isolationLevel, TransactionContextKind kind, CancellationToken cancellationToken)
    {
        // The manager registers the transaction (its immutable kind included), lists it as open
        // and counts it in one step under its lock, which waits on no apply, checkpoint or log gate.
        // Disposal therefore sees the kind before it can end a pin.
        var context = await _manager.BeginListedAsync(isolationLevel, kind, cancellationToken).ConfigureAwait(false);

        if (BeforeBeginReturnsAsync is { } beforeReturning)
        {
            await beforeReturning(context).ConfigureAwait(false);
        }

        TransactionEventSource.Log.TransactionBegun(_storage, context);
        return context;
    }

    /// <summary>
    /// Commits the transaction through the manager. For an enrolled writer, the
    /// journal-bound log appends the commit record and awaits durability (which,
    /// by journal ordering, also makes every statement bracket's records durable)
    /// while the transaction is still in the manager's active table; the version
    /// store then retains the writer's tombstones for pruning. A reader ends and
    /// releases its locks without appending a lifecycle record or awaiting durability.
    /// </summary>
    /// <remarks>
    /// Await the task once. A caller that has to block sets
    /// <see cref="TransactionContext.BlockingCaller"/> before the call and blocks on
    /// <see cref="ValueTask.AsTask"/>.
    /// </remarks>
    /// <param name="context">The transaction to commit.</param>
    /// <param name="cancellationToken">
    /// Observed only before the manager claims the end. A token canceled by then leaves
    /// the transaction active; a started commit completes without observing the token.
    /// </param>
    /// <returns>A task that completes when the transaction's commit ends.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled before the commit started.</exception>
    /// <exception cref="TransactionAbortedException">The transaction was aborted instead of committed.</exception>
    /// <exception cref="TransactionCommitUnconfirmedException">
    /// The transaction committed, but its commit record could not be made durable (see
    /// <see cref="TransactionManager.CommitAsync"/>). Its tombstones are retained for
    /// pruning like those of any committed writer.
    /// </exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask CommitAsync(TransactionContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await _manager.CommitAsync(context, cancellationToken).ConfigureAwait(false);

            // Without an admitted apply or a savepoint the version store has no ledger to complete.
            if (context.HadEffects)
            {
                _versionStore.OnCommitted(context.Sequence);
            }

            TransactionEventSource.Log.TransactionCommitted(_storage, context);
        }
        catch (TransactionCommitUnconfirmedException exception)
        {
            _versionStore.OnCommitted(context.Sequence);
            TransactionEventSource.Log.CommitUnconfirmed(_storage, context, exception);
            throw;
        }
        finally
        {
            UntrackEnded(context);
        }
    }

    /// <summary>
    /// Commits page changes and the transaction's row versions with one journal record,
    /// then publishes the corresponding in-memory changes as the rows become visible.
    /// </summary>
    /// <param name="context">The transaction to end, even if it applied no statement.</param>
    /// <param name="write">
    /// Makes the page changes synchronously under the statement permit. Acquire model locks
    /// beforehand. Do not retain, complete or dispose the supplied bracket.
    /// </param>
    /// <param name="publish">
    /// Installs the new image under the manager's snapshot lock. This must be short, must
    /// not call back into the coordinator or manager and must not throw. It runs even if
    /// confirmation of the written commit failed.
    /// </param>
    /// <param name="cancellationToken">Observed only before the end is claimed.</param>
    /// <returns>A task to await once. Blocking callers set <see cref="TransactionContext.BlockingCaller"/>.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation preceded the claim.</exception>
    /// <exception cref="ObjectDisposedException">The manager has closed.</exception>
    /// <exception cref="StorageTransactionException">This flow already owns the storage gate.</exception>
    /// <exception cref="Exception">Pending partial undo, classified by <see cref="GetUndoFailureCode"/>.</exception>
    /// <exception cref="TransactionAbortedException">
    /// The context cannot be ended here or the commit failed before its record was written.
    /// </exception>
    /// <exception cref="TransactionCommitUnconfirmedException">
    /// The record was written but confirmation or publication failed. The transaction ended committed.
    /// </exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask CommitAsync(
        TransactionContext context,
        Action<StorageTransaction> write,
        Action publish,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(publish);

        bool claimed = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _applyGate.ThrowIfWriteNested();
            // Even a transaction with no statements needs the bracket and the disposal barrier.
            _manager.ClaimEnd(context);
            claimed = true;
            await context.WaitForAppliesAsync().ConfigureAwait(false);
            if (context.HasFailedCompensation)
            {
                if (_manager.ReopenAfterFailedCompensation(context))
                {
                    throw new TransactionUndoException("CK04009", ErrorMessages.PartialUndoPending);
                }
                await _manager.EndAbortedAsync(context, TransactionState.Faulted).ConfigureAwait(false);
                throw TransactionManager.AbortedByDisposal(context);
            }

            long sequence = (long)context.Sequence.Value;
            bool appended = false;
            TransactionCommitUnconfirmedException? unconfirmed = null;
            try
            {
                if (context.BlockingCaller) { _applyGate.Wait(default, "PageCommit", sequence, drain: true); }
                else { await _applyGate.WaitAsync(default, "PageCommit", sequence, drain: true).ConfigureAwait(false); }

                long lsn;
                TransactionCheckpointInterlock.Ownership? ownership = null;
                try
                {
                    ownership = BeginApplyScope();
                    using var bracket = _storage.BeginTransaction(sequence);
                    write(bracket);
                    lsn = _log.CommitPages(bracket, out appended);
                }
                finally
                {
                    try { _applyGate.Release(); }
                    finally { EndApplyScope(ownership); }
                }

                if (context.BlockingCaller) { _storage.EnsureCommitDurable(lsn); }
                else { await _storage.EnsureCommitDurableAsync(lsn).ConfigureAwait(false); }
            }
            catch (Exception failure) when (!appended)
            {
                // Any callback failure is an abort, regardless of its exception type.
                // The bracket has rolled back and undo can acquire the permit again.
                await _manager.EndAbortedAsync(context, TransactionState.Faulted).ConfigureAwait(false);
                throw _manager.CommitRecordFailed(context, failure);
            }
            catch (Exception failure)
            {
                // No failure after append, including at gate release, permits row undo.
                // A failed force fences itself. A failed notification can also stop
                // confirmation, and has to fence the same uncertain outcome.
                var cause = _storage.IsOffline ? failure : FenceCommitted(ErrorMessages.PageConfirmationFailed, failure);
                unconfirmed = new TransactionCommitUnconfirmedException(
                    JournalTransactionLog.UnconfirmedMessage(context.Sequence), cause);
            }

            try { _manager.PublishCommitted(context, () => Publish(publish)); }
            catch (StorageOfflineException failure)
            {
                unconfirmed ??= new TransactionCommitUnconfirmedException(ErrorMessages.PagePublicationFailed, failure);
            }

            if (context.HadEffects) { _versionStore.OnCommitted(context.Sequence); }
            if (unconfirmed is not null)
            {
                TransactionEventSource.Log.CommitUnconfirmed(_storage, context, unconfirmed);
                throw unconfirmed;
            }
            TransactionEventSource.Log.TransactionCommitted(_storage, context);
        }
        finally
        {
            // Even a refused end must unlist a context the manager already ended.
            try { UntrackEnded(context); }
            finally { if (claimed) { _manager.ExitEnd(); } }
        }
    }

    private void Publish(Action publish)
    {
        try { publish(); }
        catch (Exception failure)
        {
            // Any failure installing the committed image must fence the storage before
            // another snapshot can see the rows. Recovery reconstructs both together.
            throw FenceCommitted(ErrorMessages.PagePublicationFailed, failure);
        }
    }

    private StorageOfflineException FenceCommitted(string reason, Exception failure)
    {
        try { _storage.TakeOffline(StorageOfflineCause.ProvisioningFailure, reason, failure); }
        catch (Exception fence)
        {
            // Allowing another operation against an unfenced, inconsistent image is unsafe.
            Environment.FailFast(nameof(FenceCommitted), fence);
        }
        return StorageOfflineException.CommitUnconfirmed(_storage.OfflineError!);
    }

    /// <summary>
    /// Rolls the transaction back through the manager: the version store's
    /// ledger physically undoes the writer's stamps (created versions deleted,
    /// tombstones cleared), and locks release. Only enrolled writers append an
    /// abort record, without awaiting its durability. A reader ends and releases
    /// its locks without appending a lifecycle record or awaiting durability.
    /// </summary>
    /// <param name="context">The transaction to roll back.</param>
    /// <param name="cancellationToken">
    /// Observed only before the rollback starts. A token canceled by then throws
    /// <see cref="OperationCanceledException"/> and leaves the transaction active;
    /// a started rollback runs to completion.
    /// </param>
    /// <remarks>
    /// A started rollback always ends the transaction (#1226), even when the abort
    /// record cannot be written. When the undo itself fails, the transaction still
    /// ends, but the writer keeps its locks and stays in flight for every snapshot
    /// until <see cref="RunVersionPurgePass"/> completes the undo; the project
    /// DESIGN.md, "Ending a transaction", records the rule.
    /// </remarks>
    public async ValueTask RollbackAsync(TransactionContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await _manager.RollbackAsync(context, cancellationToken).ConfigureAwait(false);
            TransactionEventSource.Log.TransactionRolledBack(_storage, context);
        }
        finally
        {
            UntrackEnded(context);
        }
    }

    /// <summary>Creates a memory-only undo scope on an active transaction.</summary>
    /// <param name="context">The current lifecycle context owned by this coordinator.</param>
    /// <param name="cancellationToken">Observed before admission; admitted controls complete.</param>
    /// <returns>The owned scope token.</returns>
    /// <exception cref="ArgumentNullException">The context is null.</exception>
    /// <exception cref="OperationCanceledException">Canceled before admission.</exception>
    /// <exception cref="Exception">An undo refusal classified by <see cref="GetUndoFailureCode"/>.</exception>
    public async ValueTask<TransactionSavepoint> CreateSavepointAsync(TransactionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        // Allocate the wrapper before admitting its kernel marker: an allocation failure must
        // never leave an anonymous scope that its caller cannot release.
        var savepoint = new TransactionSavepoint(this, context);
        savepoint.Marker = await CreateUndoMarkerAsync(context, cancellationToken).ConfigureAwait(false);
        return savepoint;
    }

    /// <summary>Releases an undo scope and every newer scope, retaining their effects.</summary>
    /// <param name="context">The current lifecycle context.</param>
    /// <param name="savepoint">The scope owned by this coordinator and transaction.</param>
    /// <param name="cancellationToken">Observed before admission.</param>
    /// <returns>A task representing completion.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="OperationCanceledException">Canceled before admission.</exception>
    /// <exception cref="Exception">An undo refusal classified by <see cref="GetUndoFailureCode"/>.</exception>
    public ValueTask ReleaseSavepointAsync(TransactionContext context, TransactionSavepoint savepoint, CancellationToken cancellationToken = default)
        => ReleaseUndoMarkerAsync(context, RequireSavepoint(context, savepoint), cancellationToken);

    /// <summary>Undoes effects after a scope, discarding descendants and retaining the target.</summary>
    /// <param name="context">The current lifecycle context.</param>
    /// <param name="savepoint">The owned target; after incomplete undo only this or an outer scope is admitted.</param>
    /// <param name="cancellationToken">Observed before admission; admitted undo completes.</param>
    /// <param name="scopesDiscarded">Optional attempt-local notification after descendants are discarded.
    /// It must not throw or call back into the coordinator. It runs once for an admitted attempt,
    /// including an attempt whose undo later fails, and never for a refused attempt.</param>
    /// <returns>A task representing completion.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="OperationCanceledException">Canceled before admission.</exception>
    /// <exception cref="Exception">An undo refusal classified by <see cref="GetUndoFailureCode"/>.</exception>
    public async ValueTask RollbackToSavepointAsync(TransactionContext context, TransactionSavepoint savepoint,
        CancellationToken cancellationToken = default, Action? scopesDiscarded = null)
    {
        var marker = RequireSavepoint(context, savepoint);
        await RunUndoControlAsync(context, marker, rollback: true, release: false, cancellationToken,
            scopesDiscarded).ConfigureAwait(false);
    }

    /// <summary>Classifies a kernel undo refusal without parsing message text.</summary>
    /// <param name="exception">The failure to classify.</param>
    /// <returns>The structured CK04 code, or null for another failure.</returns>
    public static string? GetUndoFailureCode(Exception exception)
        => TransactionRecordSpace.GetUndoFailureCode(exception);

    /// <summary>Gets whether incomplete undo fences reads, writes and commit for this context.</summary>
    /// <param name="context">The context whose shared lifecycle is inspected.</param>
    /// <returns>True while undo needs retry or whole rollback.</returns>
    /// <exception cref="ArgumentNullException">The context is null.</exception>
    public static bool IsPartialUndoPending(TransactionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.PartialUndoPending;
    }

    private TransactionUndoMarker RequireSavepoint(TransactionContext context, TransactionSavepoint savepoint)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(savepoint);
        if (!ReferenceEquals(this, savepoint.Coordinator) || !ReferenceEquals(context, savepoint.Context))
        { throw new TransactionUndoException("CK04008", ErrorMessages.UndoMarkerInvalid); }
        return savepoint.Marker;
    }

    // Anonymous backend controls remain internal behind the owned coordinator surface.
    internal ValueTask<TransactionUndoMarker> CreateUndoMarkerAsync(TransactionContext context, CancellationToken cancellationToken = default)
        => RunUndoControlAsync(context, null, rollback: false, release: false, cancellationToken);

    internal async ValueTask ReleaseUndoMarkerAsync(TransactionContext context, TransactionUndoMarker marker, CancellationToken cancellationToken = default)
        => _ = await RunUndoControlAsync(context, marker, rollback: false, release: true, cancellationToken).ConfigureAwait(false);

    internal async ValueTask RollbackToUndoMarkerAsync(TransactionContext context, TransactionUndoMarker marker, CancellationToken cancellationToken = default)
        => _ = await RunUndoControlAsync(context, marker, rollback: true, release: false, cancellationToken).ConfigureAwait(false);

    // Deterministic admission seams for the owning test assembly.
    internal Action? UndoMarkerValidated { get; set; }
    internal Action? UndoControlAdmitted { get; set; }

    private async ValueTask<TransactionUndoMarker> RunUndoControlAsync(TransactionContext context, TransactionUndoMarker? marker,
        bool rollback, bool release, CancellationToken cancellationToken, Action? scopeDiscarded = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (rollback || release) { ArgumentNullException.ThrowIfNull(marker); }
        ThrowIfInsideApply();
        if (!rollback)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var owner = _manager.EnterUndoControl(context, out _);
            try
            {
                UndoControlAdmitted?.Invoke();
                if (release)
                {
                    bool anyMarkers = _versionStore.ReleaseMarker(context.Sequence, marker!);
                    _lockManager.ReleaseUndoMarkers(context.Sequence, anyMarkers);
                    context.MarkUndoScopes(anyMarkers);
                    _records.UndoScopesChanged(context.Sequence, anyMarkers, _versionStore);
                }
                else
                {
                    marker = _versionStore.CreateMarker(context.Sequence);
                    try
                    {
                        _lockManager.CreateUndoMarker(context.Sequence, marker);
                        context.MarkUndoScopes();
                        _records.UndoScopesChanged(context.Sequence, true, _versionStore);
                    }
                    catch
                    {
                        // A failed registration must not strand a marker whose token was
                        // never returned. Model hooks are exception-atomic on creation;
                        // release/end notifications are nonthrowing lifecycle cleanup.
                        bool anyMarkers = _versionStore.ReleaseMarker(context.Sequence, marker);
                        _lockManager.ReleaseUndoMarkers(context.Sequence, anyMarkers);
                        context.MarkUndoScopes(anyMarkers);
                        _records.UndoScopesChanged(context.Sequence, anyMarkers, _versionStore);
                        throw;
                    }
                }
                return marker!;
            }
            finally { owner.ExitApply(undoControl: true); }
        }

        cancellationToken.ThrowIfCancellationRequested();
        // Release does not take the apply gate. Validate optimistically, then revalidate
        // under admitted control before starting undo; a release can win between them.
        _versionStore.ValidateMarker(context.Sequence, marker!);
        UndoMarkerValidated?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        var undoOwner = _manager.EnterUndoControl(context, out bool undoWasPending, rollback: true);
        try
        {
            try
            {
                _versionStore.BeginRollbackToMarker(context.Sequence, marker!);
                scopeDiscarded?.Invoke();
            }
            catch
            {
                // Validation failed before the store installed Pending or did any undo.
                // Only this attempt's newly installed retry fence may be removed.
                if (!undoWasPending) { undoOwner.CompletePartialUndo(); }
                throw;
            }

            if (!_versionStore.BuildRollbackLookup(context.Sequence, marker!))
            {
                // Exclusive writer admission makes a memory-only or empty suffix independent of the gate.
                await _versionStore.RollbackToMarkerUnderGateAsync(context.Sequence, marker!).ConfigureAwait(false);
                _lockManager.RollbackToUndoMarker(context.Sequence, marker!);
                undoOwner.CompletePartialUndo();
                return marker!;
            }
            // Admission freezes this writer's ledger and end before prefix work. Other
            // writers retain the apply gate until physical undo actually needs it.
            await _applyGate.WaitAsync(bracketClass: "PartialUndo", owner: unchecked((long)context.Sequence.Value), drain: true).ConfigureAwait(false);
            TransactionCheckpointInterlock.Ownership? ownership = null;
            try
            {
                ownership = BeginApplyScope();
                await _versionStore.RollbackToMarkerUnderGateAsync(context.Sequence, marker!).ConfigureAwait(false);
                _lockManager.RollbackToUndoMarker(context.Sequence, marker!);
                undoOwner.CompletePartialUndo();
                return marker!;
            }
            finally
            {
                try { _applyGate.Release(); }
                finally { EndApplyScope(ownership); }
            }
        }
        finally { undoOwner.ExitApply(undoControl: true); }
    }

    /// <summary>Applies reversible transaction-owned memory without enrolling a durable writer.</summary>
    /// <typeparam name="T">The change result.</typeparam>
    /// <param name="context">The transaction or its statement view; callers serialize its operations.</param>
    /// <param name="undo">An idempotent memory before-image restored through its statement-rollback hook.</param>
    /// <param name="change">The memory change. It must not perform storage I/O or wait for lock-table grants.</param>
    /// <param name="cancellationToken">Observed before admission.</param>
    /// <returns>The change result.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="TransactionAbortedException">The transaction is ending or ended.</exception>
    /// <exception cref="TransactionUndoException"><paramref name="context"/> belongs to another transaction manager (CK04008),
    /// or incomplete undo fences the transaction.</exception>
    /// <exception cref="OperationCanceledException">Canceled before admission.</exception>
    /// <remarks>The before-image is recorded before mutation and retained until scope or whole undo.
    /// No storage bracket, journal record or durability wait is created.</remarks>
    public T ApplyMemoryChange<T>(TransactionContext context, RecordVersionIndex undo, Func<T> change,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(undo);
        ArgumentNullException.ThrowIfNull(change);
        if (!ReferenceEquals(context.Manager, _manager))
        { throw new TransactionUndoException("CK04008", ErrorMessages.UndoContextInvalid); }
        cancellationToken.ThrowIfCancellationRequested();
        // Lock order: manager/context admission (released) -> ledger (released) -> model.
        // No ledger monitor spans a model callback, and no model monitor spans admission.
        // The apply count makes ends drain this memory change.
        var owner = _manager.EnterApply(context, cancellationToken, enrollWriter: false);
        try
        {
            _versionStore.RecordMemoryUndo(context.Sequence, undo);
            return change();
        }
        finally { owner.ExitApply(); }
    }

    /// <summary>
    /// Reads what the transaction itself wrote. A rollback of the transaction or to a savepoint, and the
    /// close of the database, wait until the read returns, so the rows and the ledger entries are there.
    /// </summary>
    /// <typeparam name="T">The result of the read.</typeparam>
    /// <param name="context">The transaction or its statement view.</param>
    /// <param name="read">The read. It is short and must not wait for a lock.</param>
    /// <param name="cancellationToken">Observed before admission.</param>
    /// <returns>The result of <paramref name="read"/>.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="TransactionAbortedException">The transaction is ending or ended.</exception>
    /// <exception cref="TransactionUndoException"><paramref name="context"/> belongs to another transaction manager (CK04008),
    /// or incomplete undo fences the transaction.</exception>
    /// <exception cref="OperationCanceledException">Canceled before admission.</exception>
    public T ReadOwnWrites<T>(TransactionContext context, Func<T> read, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(read);
        if (!ReferenceEquals(context.Manager, _manager))
        { throw new TransactionUndoException("CK04008", ErrorMessages.UndoContextInvalid); }
        cancellationToken.ThrowIfCancellationRequested();
        var owner = _manager.EnterApply(context, cancellationToken, enrollWriter: false);
        try { return read(); }
        finally { owner.ExitApply(); }
    }

    /// <summary>
    /// Applies a statement's physical mutations: acquires the apply gate (one
    /// writer statement applies at a time — page conflicts cannot exist), opens
    /// the statement's storage bracket, registers it as the context's current
    /// bracket for the pairing seam, runs the apply, and commits the bracket
    /// non-durably (the transaction's commit record owns durability). Any
    /// failure rolls the statement bracket back physically — the statement
    /// never half-applies.
    /// </summary>
    /// <typeparam name="T">The apply result type.</typeparam>
    /// <param name="context">The transaction the statement belongs to.</param>
    /// <param name="apply">The physical mutations, given the statement bracket.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The apply result.</returns>
    public ValueTask<T> ApplyStatementAsync<T>(
        TransactionContext context,
        Func<StorageTransaction, T> apply,
        CancellationToken cancellationToken = default)
        => ApplyStatementAsync(context, bracket => new ValueTask<T>(apply(bracket)), durable: false, cancellationToken);

    /// <summary>
    /// The asynchronous form of the statement apply, for statement bodies that
    /// drive index maintenance (index mutations are asynchronous surfaces).
    /// <b>Invariant: nothing awaited inside the gate may actually wait.</b> The
    /// only awaits index maintenance performs are unique-key lock acquisitions,
    /// and the executor pre-acquires every unique key lock in its lock phase —
    /// before the gate — so the index's internal acquisition is a same-owner
    /// re-grant that completes synchronously. A genuine wait inside the gate
    /// would be invisible to the lock manager's deadlock detection (the recorded
    /// page-conflict-fallback lesson), so <see cref="LockManager"/> refuses it:
    /// a request that would wait inside the apply fails with
    /// <see cref="InvalidOperationException"/>, which rolls the statement's
    /// bracket back (#1390).
    /// </summary>
    /// <typeparam name="T">The apply result type.</typeparam>
    /// <param name="context">The transaction the statement belongs to.</param>
    /// <param name="apply">The physical mutations, given the statement bracket.</param>
    /// <param name="durable">
    /// When true the bracket commits durably before the apply returns. When false
    /// the logical transaction's commit record or a later durable bracket in the
    /// same journal confirms the changes.
    /// </param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <param name="committed">
    /// Runs with the apply result once the bracket has committed. The transaction cannot end before it
    /// returns, not even on another thread, so an undo finds what it did. State in memory that the
    /// undo repairs is changed here and not after this method returns. The statement stays applied
    /// when it throws.
    /// </param>
    /// <param name="rolledBack">
    /// Runs when the statement was not applied, before another statement can begin. State in memory
    /// that belongs to the statement's pages is given up here. The pages are restored by then, unless
    /// a failed commit took the storage offline. It must not throw.
    /// </param>
    /// <returns>The apply result.</returns>
    /// <exception cref="TransactionAbortedException">
    /// The transaction has ended, or its commit, rollback or abort has begun: the
    /// statement was not applied. A transaction can end on another thread while one
    /// of its statements runs (a session closing, a host rolling back a wire
    /// session's transaction); its brackets stop at the end, because a bracket
    /// applied after the rollback's undo would carry a sequence every snapshot then
    /// reads as committed, and nothing would ever undo it.
    /// </exception>
    /// <exception cref="TransactionUndoException">
    /// CK04009: partial undo is running or incomplete. Failed statement compensation retains
    /// the statement and repair failures in an inner <see cref="AggregateException"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException">Gate acquisition or a wait for a memory-only undo control was canceled.</exception>
    /// <exception cref="TransactionAdmissionCanceledException">The wait for a journal checkpoint was canceled.</exception>
    /// <exception cref="StorageOfflineException">The storage is offline.</exception>
    /// <exception cref="ObjectDisposedException">Admission has closed.</exception>
    /// <remarks>Waits for checkpoint admission, the database apply gate and any admitted marker create or release.</remarks>
    public async ValueTask<T> ApplyStatementAsync<T>(
        TransactionContext context,
        Func<StorageTransaction, ValueTask<T>> apply,
        bool durable = false,
        CancellationToken cancellationToken = default,
        Action<T>? committed = null,
        Action? rolledBack = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(apply);

        long sequence = unchecked((long)context.Sequence.Value);
        if (context.BlockingCaller) { _applyGate.Wait(cancellationToken, "Statement", sequence); }
        else { await _applyGate.WaitAsync(cancellationToken, "Statement", sequence).ConfigureAwait(false); }
        TransactionCheckpointInterlock.Ownership? ownership = null;
        try
        {
            ownership = BeginApplyScope();
            // Admission under the gate: a statement queued on the gate when its
            // transaction's end began is refused, and an end waits for the one
            // admitted apply of its context to exit before it undoes or commits.
            var owner = _manager.EnterApply(context, cancellationToken);

            try
            {
                var bracket = _storage.BeginTransaction("Statement", unchecked((long)context.Sequence.Value));
                _versionStore.BeginStatement(context.Sequence);

                lock (_sync)
                {
                    _statementBrackets[context.Sequence.Value] = bracket;
                }

                bool applied = false;
                try
                {
                    var result = await apply(bracket).ConfigureAwait(false);
                    bracket.Commit(awaitDurability: durable);
                    applied = true;
                    committed?.Invoke(result);
                    return result;
                }
                catch (Exception statementFailure)
                {
                    bool restoring = bracket.IsActive;
                    if (bracket.IsActive)
                    {
                        try
                        {
                            bracket.Rollback();
                        }
                        catch
                        {
                            // Checked in the handler, not in an exception filter: a filter runs
                            // before the storage's finally block ends the bracket, so it would
                            // still see the bracket active.
                            if (bracket.IsActive)
                            {
                                throw;
                            }

                            // The bracket ended and the storage is offline: either only its
                            // rollback record, which is advisory, was lost, or its pages could not
                            // be restored, and recovery rebuilds them. The statement's own failure
                            // is the error the caller must see.
                        }
                    }

                    if (restoring)
                    {
                        try { _versionStore.DiscardStatementSuffix(context.Sequence); }
                        catch (Exception repairFailure)
                        {
                            owner.MarkPartialUndoPending();
                            throw new TransactionUndoException("CK04009", ErrorMessages.PartialUndoPending,
                                new AggregateException(statementFailure, repairFailure));
                        }
                    }
                    throw;
                }
                finally
                {
                    if (!applied) { rolledBack?.Invoke(); }
                    _versionStore.EndStatement();
                    lock (_sync)
                    {
                        _statementBrackets.Remove(context.Sequence.Value);
                    }
                }
            }
            finally
            {
                owner.ExitApply();
            }
        }
        finally
        {
            try { _applyGate.Release(); }
            finally { EndApplyScope(ownership); }
        }
    }

    /// <summary>
    /// Runs the first half of open-time transaction recovery: classifies every
    /// sequence in the recovered journal (<see cref="TransactionRecovery.Analyze"/>),
    /// scrubs every unproven writer's stamps out of the record space (the
    /// open-time form of <see cref="VersionStore.PurgeWriterAsync"/> — one pass
    /// instead of one scan per writer, because the in-memory ledger died with
    /// the process), seeds the prunable set with surviving committed tombstones,
    /// and anchors the prune bound. When every writer committed, it reads no page:
    /// the version purge searches for the tombstones while the storage is in use
    /// (<see cref="HasVersionSearchWork"/>). The caller scrubs any structures of its own
    /// (secondary indexes) with the returned plan, then calls
    /// <see cref="CompleteRecovery"/> — the checkpoint must come last because
    /// advancing the redo point removes the lifecycle records classification reads.
    /// </summary>
    /// <param name="cancellationToken">Checked between journal identities during
    /// classification and before each page, slot and mutation batch during the scrub.</param>
    /// <returns>The recovery classification, for the caller's own scrub passes.</returns>
    /// <exception cref="StorageTransactionException">The flow is already writing on this storage.</exception>
    /// <exception cref="OperationCanceledException">Recovery was interrupted; the caller must retain its classification journal.</exception>
    /// <remarks>
    /// The checkpoint record at the redo point names the writers whose begin
    /// records precede it. Their later commit records still decide the outcome.
    /// </remarks>
    public TransactionRecoveryPlan AnalyzeAndScrub(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GuardIndependentWrites) { _applyGate.ThrowIfWriteNested(); }
        var ownership = _applyGate.MarkOwnership();
        try
        {
            var plan = TransactionRecovery.Analyze(_journal, cancellationToken);

            // Only a writer that did not commit needs every page read here. The versions that
            // committed writers deleted can wait for the purge, which searches for them.
            bool scrub = plan.Aborted.Count != 0;
            if (scrub) { _versionStore.ScrubRecovered(plan.Aborted, cancellationToken); }

            // Anchor the prune bound above every pre-restart stamp: the fresh
            // manager has assigned nothing yet, so its idle oldest-active bound
            // trails the storage's sequence namespace — a reserved sequence is a
            // proven ceiling over every stamp the record space can carry.
            _recoveredSequenceFloor = new TransactionSequence((ulong)_storage.ReserveTransactionSequence());
            if (!scrub) { _versionStore.StartSearch(_recoveredSequenceFloor); }

            TransactionEventSource.Log.RecoveryAnalyzed(_storage, plan);
            return plan;
        }
        finally { _applyGate.ClearOwnership(ownership); }
    }

    /// <summary>
    /// Completes open-time recovery: starts the journal clean with the
    /// open-time checkpoint deferred by the engine. No
    /// logical transactions exist yet, so the active list is empty.
    /// </summary>
    /// <param name="cancellationToken">Observed before entering the atomic checkpoint.</param>
    /// <exception cref="OperationCanceledException">The token was canceled before the checkpoint.</exception>
    public void CompleteRecovery(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ownership = _applyGate.MarkOwnership();
        try { _storage.Checkpoint(); }
        finally { _applyGate.ClearOwnership(ownership); }
    }

    /// <summary>
    /// Checkpoints the data storage while logical transactions may be in flight:
    /// the checkpoint record carries the sequences
    /// of every in-flight <em>writer</em> — a transaction that applied a statement and
    /// so can have stamped row versions, including a rolled-back writer whose undo is
    /// deferred — captured atomically with its append (no lifecycle record can land
    /// in between), so recovery classification stays sound. A reader stamps nothing and
    /// is not listed; if it applies a statement after the checkpoint, its sequence is
    /// first announced again with a begin record, so the journal names it before its
    /// first stamp exists.
    /// </summary>
    /// <exception cref="StorageTransactionException">
    /// A storage-level bracket is still active, or the call came from inside a statement apply
    /// of this coordinator (<see cref="ApplyStatementAsync{T}(TransactionContext, Func{StorageTransaction, ValueTask{T}}, bool, CancellationToken)"/>),
    /// whose apply gate the checkpoint would wait for forever.
    /// </exception>
    public void Checkpoint() => Checkpoint(CancellationToken.None);

    /// <summary>
    /// Checkpoints the data storage (see <see cref="Checkpoint()"/>), first waiting for the
    /// statement apply gate, so no statement bracket of this coordinator is open when the
    /// storage counts its active brackets.
    /// </summary>
    /// <param name="cancellationToken">Cancels the gate wait or checkpoint work before publication.</param>
    /// <exception cref="StorageTransactionException">
    /// A storage-level bracket that does not go through the apply gate is still active, or the
    /// call came from inside a statement apply or synchronous raw scope holding this coordinator's gate.
    /// </exception>
    /// <exception cref="OperationCanceledException">The gate wait or checkpoint was canceled.</exception>
    /// <remarks>
    /// A checkpoint starts only while no storage bracket is active. The
    /// coordinator runs statement, logical undo and prune brackets under the apply gate.
    /// Recovery scrubs run outside the gate during exclusive open, before any session exists.
    /// Without the gate, a checkpoint under sustained writes found a bracket open nearly
    /// every time, was refused as busy, and the journal grew without bound. Taking
    /// the gate waits for the statement already applying, however long it runs (an index build
    /// or an <c>UPDATE</c> applies in one bracket); a caller that checkpoints several
    /// databases in turn uses <see cref="TryCheckpoint"/>, so one long statement does not hold
    /// up the others (#1254).
    /// </remarks>
    public void Checkpoint(CancellationToken cancellationToken)
    {
        ThrowIfInsideApply();
        _applyGate.Checkpoint(cancellationToken);
    }

    /// <summary>
    /// Finishes a checkpoint handed off by the last gate holder, or starts and
    /// finishes one if the gate can be taken within <paramref name="gateTimeout"/>.
    /// A busy gate defers only BEGIN to its holder. A later worker pass collects it.
    /// </summary>
    /// <param name="gateTimeout">
    /// The longest the call waits for the gate; <see cref="TimeSpan.Zero"/> takes it only when it
    /// is free.
    /// </param>
    /// <param name="cancellationToken">Cancels the gate wait or checkpoint work before publication.</param>
    /// <returns>
    /// True when the checkpoint finished on this call. False when a gate holder
    /// will start it or another worker is finishing it.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="gateTimeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or exceeds
    /// <see cref="int.MaxValue"/> milliseconds.
    /// </exception>
    /// <exception cref="StorageTransactionException">
    /// A storage-level bracket that does not go through the apply gate is still active, or the
    /// call came from inside a statement apply of this coordinator.
    /// </exception>
    /// <exception cref="OperationCanceledException">The gate wait or checkpoint was canceled.</exception>
    /// <exception cref="Exception">
    /// The failure of a checkpoint an operation ran for an earlier deferred request, thrown once,
    /// before this call does anything else.
    /// </exception>
    /// <remarks>
    /// Each engine dispatches checkpoint work to a separate lane per database.
    /// A statement, raw scope or maintenance pass that holds the apply gate
    /// captures the writer list and starts the checkpoint as it releases that gate.
    /// The lane writes the pages and publishes the header outside both gates.
    /// A storage bracket still open outside the gate leaves the request pending.
    /// A failure during the handoff reaches the next worker attempt.
    /// </remarks>
    public bool TryCheckpoint(TimeSpan gateTimeout, CancellationToken cancellationToken)
    {
        ThrowIfInsideApply();
        return _applyGate.TryCheckpoint(gateTimeout, cancellationToken);
    }

    /// <summary>
    /// Refuses maintenance asked for from inside one of this coordinator's statement applies:
    /// the apply gate is not reentrant, so waiting for it there would never end.
    /// </summary>
    private void ThrowIfInsideApply()
    {
        if (IsApplying)
        {
            throw new StorageTransactionException(
                ErrorMessages.CoordinatorThrowIfInsideApplyFailure);
        }
    }

    /// <summary>
    /// Runs one maintenance pass for the version-purge worker: retries any
    /// aborted writer whose undo previously failed, then prunes record and index versions below
    /// the safe bound — the minimum snapshot floor of every active transaction
    /// (a long-running snapshot pins its view), or the next sequence when idle.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the pass between writers and prune batches; a rolled-back writer's
    /// undo, once started, runs to completion.
    /// </param>
    /// <param name="finishSearch">
    /// Whether the search for versions deleted before the storage was opened ends in this pass. A
    /// worker passes false: the pass then searches up to 256 pages, and
    /// <see cref="ContinueVersionPurge"/> goes on while <see cref="HasVersionSearchWork"/> is true.
    /// </param>
    /// <returns>The number of record versions and index entries physically reclaimed or undone.</returns>
    /// <remarks>
    /// A rollback whose undo failed ended its transaction but left the writer in
    /// flight, holding its locks. The pass retries that undo through the manager,
    /// which releases the writer — abort record, active table, locks — as soon as
    /// the undo completes. A retry that fails again is rethrown at the end of the pass,
    /// after every deferred writer was attempted and the rest of the pass ran, so a
    /// writer whose undo keeps failing does not stop the reclamation of committed
    /// tombstones below it; the writer waits for the next pass. A writer queued by a
    /// direct <see cref="VersionStore.PurgeWriterAsync"/> caller is retried the same way.
    /// The first visit considers up to 65,536 eligible versions. While
    /// <see cref="HasVersionPurgeWork"/> is true, call <see cref="ContinueVersionPurge"/>
    /// to finish the round. A failed read leaves the tombstone for the next round.
    /// The last visit reports the first read failure (#1342).
    /// The search comes before the prune, so the pass reclaims what it finds. It skips a damaged
    /// page and throws the first one's failure at the end. An I/O error or a full page cache ends
    /// the search of this pass, which throws it, and the next pass goes on with the same page. After
    /// three such failures the search skips these pages too.
    /// </remarks>
    /// <exception cref="StorageTransactionException">Called inside this coordinator's statement apply.</exception>
    public long RunVersionPurgePass(CancellationToken cancellationToken, bool finishSearch = true)
    {
        ThrowIfInsideApply();
        // Timed only while a listener takes the pass event (event-source.md, rule 9).
        bool timed = TransactionEventSource.Log.IsEnabled(EventLevel.Verbose, TransactionEventSource.Keywords.Purge);
        long started = timed ? Stopwatch.GetTimestamp() : 0;
        long total = 0;
        ExceptionDispatchInfo? deferredFailure = null;

        try
        {
            total += _manager.RetryDeferredUndoAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is not ObjectDisposedException && !cancellationToken.IsCancellationRequested)
        {
            // The writers still deferred keep their place in the active table, so the safe
            // prune bound below stays under their sequences: pruning cannot reach their
            // versions, only committed tombstones older than them.
            deferredFailure = ExceptionDispatchInfo.Capture(exception);
        }

        // Writers queued by a direct PurgeWriterAsync caller; the manager owns the rest. A failed
        // undo requeues its writer and is rethrown at the end of the pass, as a deferred one is,
        // so a version page that cannot be read does not stop the prune below (#1342).
        foreach (ulong writer in _versionStore.PendingAbortedPurges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_manager.IsUndoDeferred(writer))
            {
                continue;
            }

            try
            {
                total += _versionStore.PurgeWriterAsync(new TransactionSequence(writer), cancellationToken)
                    .AsTask().GetAwaiter().GetResult();
            }
            catch (Exception exception) when (exception is not ObjectDisposedException && !cancellationToken.IsCancellationRequested)
            {
                deferredFailure ??= ExceptionDispatchInfo.Capture(exception);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // An undo that failed does not stop the search, just as it does not stop the prune.
        SearchVersions(finishSearch ? int.MaxValue : SearchVisitLimit, finishSearch, cancellationToken);

        var bound = GetSafePruneBound();
        _versionStore.StartPruneRound();
        var round = _versionStore.PruneRoundAsync(bound, VersionVisitLimit, cancellationToken);
        var visit = round.IsCompletedSuccessfully ? round.Result : round.AsTask().GetAwaiter().GetResult();
        total += visit.Pruned;

        // A damaged record page must not prevent independent index reclamation.
        deferredFailure ??= visit.Failure;

        if (_indexPruner is not null)
        {
            try
            {
                _applyGate.Wait(cancellationToken, "IndexPrune", waitForAdmission: false);
                TransactionCheckpointInterlock.Ownership? ownership = null;
                try
                {
                    ownership = _applyGate.MarkOwnership();
                    var pending = _indexPruner(bound, cancellationToken);
                    total += pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
                }
                finally
                {
                    try { _applyGate.Release(); }
                    finally { _applyGate.ClearOwnership(ownership); }
                }
            }
            catch (TransactionAdmissionCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (Exception exception) when (exception is not (ObjectDisposedException or OperationCanceledException or OutOfMemoryException)
                && !cancellationToken.IsCancellationRequested)
            {
                deferredFailure ??= ExceptionDispatchInfo.Capture(exception);
            }
        }

        if (timed)
        {
            TransactionEventSource.Log.VersionPurgePass(_storage, total, _versionStore.PrunableCount, started);
        }

        (deferredFailure ?? _versionStore.TakeSearchFailure())?.Throw();
        return total;
    }

    /// <summary>
    /// Gets a value indicating whether the last <see cref="RunVersionPurgePass"/> left old versions
    /// for <see cref="ContinueVersionPurge"/>.
    /// </summary>
    public bool HasVersionPurgeWork => _versionStore.HasPruneWork;

    /// <summary>
    /// Gets a value indicating whether pages are left that nobody has searched for the versions
    /// deleted before the storage was opened. <see cref="ContinueVersionPurge"/> goes on with them.
    /// </summary>
    public bool HasVersionSearchWork => _versionStore.HasSearchWork;

    internal int VersionVisitLimit { get; set; } = versionsPerVisit;

    internal int SearchVisitLimit { get; set; } = pagesPerVisit;

    /// <summary>
    /// Goes on with the old versions the last <see cref="RunVersionPurgePass"/> left. When it left
    /// none, searches up to 256 pages for versions deleted before the open and reclaims those.
    /// </summary>
    /// <param name="cancellationToken">Cancels between two holds of the apply gate.</param>
    /// <returns>The number of versions reclaimed.</returns>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <exception cref="StorageTransactionException">Called inside this coordinator's statement apply or a page is busy.</exception>
    public long ContinueVersionPurge(CancellationToken cancellationToken = default)
    {
        ThrowIfInsideApply();
        bool timed = TransactionEventSource.Log.IsEnabled(EventLevel.Verbose, TransactionEventSource.Keywords.Purge);
        long started = timed ? Stopwatch.GetTimestamp() : 0;
        if (!_versionStore.HasPruneWork && SearchVersions(SearchVisitLimit, finish: false, cancellationToken) != 0)
        {
            _versionStore.StartPruneRound();
        }

        var round = _versionStore.PruneRoundAsync(GetSafePruneBound(), VersionVisitLimit, cancellationToken);
        var visit = round.IsCompletedSuccessfully ? round.Result : round.AsTask().GetAwaiter().GetResult();
        if (timed)
        {
            TransactionEventSource.Log.VersionPurgePass(_storage, visit.Pruned, _versionStore.PrunableCount, started);
        }

        (visit.Failure ?? _versionStore.TakeSearchFailure())?.Throw();
        return visit.Pruned;
    }

    private int SearchVersions(int limit, bool finish, CancellationToken cancellationToken)
    {
        if (!_versionStore.HasSearchWork) { return 0; }
        var search = _versionStore.SearchAsync(limit, finish, cancellationToken);
        return search.IsCompletedSuccessfully ? search.Result : search.AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Gets a conservative exclusive bound below which committed tombstones are no longer visible to any live or future snapshot.</summary>
    /// <remarks>Includes the snapshot of an ended transaction until this coordinator finished its end.</remarks>
    public TransactionSequence PruneBound => GetSafePruneBound();

    /// <summary>
    /// Computes the prune bound no live or future snapshot can see below: the
    /// manager's <see cref="TransactionManager.PruneBound"/>, the minimum of every
    /// active sequence and of every active snapshot or serializable transaction's
    /// <see cref="TransactionSnapshot.Minimum"/>, taken atomically with
    /// <see cref="TransactionManager.BeginAsync"/>. The oldest active sequence alone
    /// is NOT safe under load: a live snapshot can hold a <em>lower</em> minimum
    /// (it captured while an older, since-committed transaction was still in
    /// flight) and must keep seeing versions that transaction's tombstones would
    /// otherwise free.
    /// </summary>
    /// <remarks>
    /// After a reopen the fresh manager's idle bound trails the storage's sequence
    /// namespace; the recovered floor is a proven ceiling over every pre-restart stamp.
    /// </remarks>
    private TransactionSequence GetSafePruneBound() => _manager.GetPruneBound(_recoveredSequenceFloor);

    /// <summary>
    /// Disposes the coordinator: the manager aborts every still-active
    /// transaction (purging its stamps through the version store's ledger)
    /// and waits for every commit or rollback already running, before the
    /// storage closes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A rolled-back writer whose undo still fails at disposal is rethrown after every
    /// other transaction was aborted. Its versions are still in the record space, and
    /// only the next open's recovery scrub can remove them, which it does only if the
    /// journal still classifies the writer at that open. An idle storage closes with
    /// an empty writer list, retiring the records that identify this writer.
    /// </para>
    /// <para>
    /// So, before rethrowing, the coordinator begins one storage bracket per such writer,
    /// adopting the writer's own sequence (<see cref="Storage.BeginTransaction(long)"/>,
    /// which writes nothing). The writer is then in flight at the physical layer too, and
    /// the storage's non-idle close flushes pages and journal while preserving the
    /// published redo point. The next open finds the writer without a commit record, classifies it
    /// as aborted and scrubs its versions, exactly as after a crash. The owner closes the
    /// storage as usual, whether or not this method throws.
    /// </para>
    /// <para>
    /// Last, it closes the storage's <see cref="TransactionCheckpointInterlock"/>: a background
    /// writer inside is waited for, and every later one is refused with
    /// <see cref="ObjectDisposedException"/>. So the storage never closes under a write.
    /// </para>
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _manager.DisposeAsync().ConfigureAwait(false);
        }
        catch when (IsStorageOffline)
        {
            // The storage went offline after a failed durable flush (#1243): it refuses every
            // write, so the aborts' undo could not run, and none is needed. The storage closes
            // without writing, and the next open's recovery classifies every writer without a
            // commit record, from the journal, as aborted and scrubs it.
        }
        catch
        {
            KeepDeferredWritersInFlight();
            throw;
        }
        finally
        {
            List<TransactionContext>? markedEnds = null;
            lock (_sync)
            {
                _statementBrackets.Clear();
            }

            // Each context still listed leaves the current-transactions gauge here, once: a commit
            // or rollback that finishes later finds it gone.
            foreach (var context in _manager.UnlistAll())
            {
                if (context.HadUndoMarkers) { (markedEnds ??= new()).Add(context); }
            }

            try
            {
                if (markedEnds is not null)
                { foreach (var context in markedEnds) { _records.TransactionEnded(context); } }
            }
            finally
            {
                _versionStore.ReleaseLedgers();
                try { await _applyGate.CloseAsync(this).ConfigureAwait(false); }
                finally { _applyGate.UnconfigureCheckpoint(this); }
            }
        }
    }

    // The brackets are deliberately never completed: the storage closes with them active,
    // and they hold no page and wrote no record, so its recovery has nothing of theirs to undo.
    private void KeepDeferredWritersInFlight()
    {
        foreach (ulong writer in _manager.GetDeferredUndoWriters())
        {
            _ = _storage.BeginTransaction((long)writer);
        }
    }

    // A commit or rollback refused before it started (a canceled token, or another end already
    // running) leaves the context active: it stays listed, so its snapshot keeps bounding the prune.
    private void UntrackEnded(TransactionContext context)
    {
        // A rejected foreign end may have the same sequence as a local writer. Only
        // this manager's contexts can drive tracking or model-ledger cleanup. Preserve
        // the manager's argument failure too when a public end receives null.
        if (context is null || !ReferenceEquals(context.Manager, _manager)) { return; }
        if (context.State == TransactionState.Active)
        {
            return;
        }

        if (context.HadUndoMarkers) { _records.TransactionEnded(context); }

        // Its statement brackets are gone: every end drains the applies, and an apply takes its
        // bracket off before it exits.
        _manager.Unlist(context);
    }

    /// <summary>
    /// Serializes lifecycle appends with the checkpoint's writer snapshot and append.
    /// A commit before the snapshot is no longer in the list and the checkpoint's
    /// journal flush covers its outcome. A commit after the snapshot follows the
    /// record that lists its writer. No durability wait holds this gate.
    /// </summary>
    /// <remarks>
    /// A reader stamps nothing. If it writes later, <see cref="EnterWriter"/> appends
    /// its begin record before the first statement bracket. Later statements need
    /// no second begin because the journal still names the writer.
    /// </remarks>
    [global::System.Diagnostics.DebuggerDisplay("GatedJournalLog")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.TransactionCoordinator.GatedJournalLog.DebugView))]
    private sealed class GatedJournalLog : TransactionLog
    {
        private readonly TransactionCoordinator _coordinator;

        // The active transactions that applied a statement: the only ones that can have
        // stamped row versions, so the only ones a checkpoint must list. A rolled-back
        // writer whose undo is deferred stays here until its abort record is appended.
        private readonly ConcurrentDictionary<long, byte> _writers = new();

        // Lock order: apply admission/checkpoint holds _applyGate before this gate;
        // BEGIN then takes Storage's transaction lock and the journal monitor.
        // Pool I/O releases its monitor before taking journal/stream locks.
        // Enrollment and lifecycle appends take this gate before the journal's monitor.
        // No manager/context lock is held here, and durability waits run outside this gate.
        private readonly object _gate = new();

        internal GatedJournalLog(TransactionCoordinator coordinator)
        {
            _coordinator = coordinator;
        }

        public override ValueTask AppendBeginAsync(TransactionSequence sequence, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Readers retain their storage-counter sequence and snapshot, but have nothing
            // to classify after a crash. The first apply enrolls them under the append gate.
            return default;
        }

        /// <summary>
        /// Records that a transaction is about to apply a statement and so may stamp row
        /// versions: append its begin record before the first physical bracket, and from now
        /// on every checkpoint lists it. A reader that outlived a checkpoint enrolls here too.
        /// </summary>
        /// <param name="sequence">The transaction's sequence.</param>
        public override void EnterWriter(TransactionSequence sequence)
        {
            lock (_gate)
            {
                long writer = (long)sequence.Value;
                if (_writers.ContainsKey(writer))
                {
                    return;
                }

                _coordinator._journal.AppendBegin(writer);
                _writers.TryAdd(writer, 0);
            }
        }

        // The caller holds the permit until after Forget. A deferred BEGIN at release
        // must see either a writer still needing undo or a commit that precedes it.
        internal long CommitPages(StorageTransaction bracket, out bool appended)
        {
            appended = false;
            var storage = _coordinator._storage;
            if (storage.CommitDurability != StorageCommitDurability.None && !storage.Journal.SupportsDurableFlush)
            {
                // Commit(false) does not check whether the later wait is possible.
                throw new NotSupportedException(ErrorMessages.PageCommitNotSupported);
            }

            lock (_gate)
            {
                _coordinator.BeforeCommitRecord?.Invoke(bracket.Sequence);
                try
                {
                    bracket.Commit(awaitDurability: false);
                    appended = true;
                }
                catch (StorageOfflineException error) when (error.CommitRecordWritten && !bracket.IsActive)
                {
                    // Storage can fail while finishing a bracket whose record exists.
                    appended = true;
                    throw;
                }
                finally
                {
                    if (appended) { Forget(bracket.Sequence); }
                }

                // Both coordinated append paths are excluded. Even an independent
                // append can only raise this bound, so the wait covers our record.
                return _coordinator._journal.LastLsn;
            }
        }

        public override ValueTask AppendCommitAsync(TransactionSequence sequence, bool blocking, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // End has drained every admitted apply before calling the log. No later apply
            // can enroll this sequence, so absence is stable without the checkpoint gate.
            // The concurrent table permits this read; all mutations still hold _gate.
            if (!_writers.ContainsKey((long)sequence.Value))
            {
                return default;
            }

            long lsn;
            lock (_gate)
            {
                if (!_writers.ContainsKey((long)sequence.Value))
                {
                    Forget((long)sequence.Value);
                    return default;
                }

                using var ownership = _coordinator._applyGate.MarkOwnership();
                _coordinator.BeforeCommitRecord?.Invoke((long)sequence.Value);
                lsn = _coordinator._journal.AppendCommit((long)sequence.Value);
                Forget((long)sequence.Value);
            }

            // If a checkpoint already retired this record, its journal flush
            // has covered it and the wait below completes immediately.
            // By journal ordering this flush also covers every statement bracket
            // the transaction committed non-durably.
            try
            {
                if (blocking)
                {
                    _coordinator._storage.EnsureCommitDurable(lsn);
                    return default;
                }
                var wait = _coordinator._storage.EnsureCommitDurableAsync(lsn);
                return wait.IsCompletedSuccessfully ? wait : JournalTransactionLog.ConfirmAsync(wait, sequence);
            }
            catch (Exception exception)
            {
                // The record is in the journal and the sequence has left the checkpoint
                // list, so recovery and every later checkpoint read the transaction as
                // committed: it can no longer abort. The failed flush took the storage
                // offline, so the reopen's recovery decides whether it survives (#1243).
                throw new TransactionCommitUnconfirmedException(JournalTransactionLog.UnconfirmedMessage(sequence), exception);
            }
        }

        public override ValueTask AppendAbortAsync(TransactionSequence sequence, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // As at commit, end admission has closed and drained the transaction's applies.
            if (!_writers.ContainsKey((long)sequence.Value))
            {
                return default;
            }

            lock (_gate)
            {
                if (!_writers.ContainsKey((long)sequence.Value))
                {
                    Forget((long)sequence.Value);
                    return default;
                }

                try
                {
                    using var ownership = _coordinator._applyGate.MarkOwnership();
                    _coordinator.BeforeAbortRecord?.Invoke((long)sequence.Value);
                    _coordinator._journal.AppendRollback((long)sequence.Value);
                }
                finally
                {
                    // The manager appends the abort record only once the writer's undo
                    // completed, so nothing of the writer is left for recovery to scrub
                    // and later checkpoints need not carry it — whether or not the
                    // advisory record itself was written (#1226).
                    Forget((long)sequence.Value);
                }
            }

            return default;
        }

        /// <summary>
        /// Captures the writer list and appends it under the lifecycle gate.
        /// The returned WRITE and END continuation runs outside both gates.
        /// </summary>
        internal Action<CancellationToken> CheckpointUnderGate(Storage storage)
        {
            long gateEntered = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                Span<long> writers = _writers.Count <= 64
                    ? stackalloc long[_writers.Count]
                    : new long[_writers.Count];

                int index = 0;
                foreach (var writer in _writers)
                {
                    writers[index++] = writer.Key;
                }

                writers.Sort();

                _coordinator.BeforeCheckpoint?.Invoke(writers.ToArray());
                return storage.BeginCheckpoint(writers, gateEntered);
            }
        }

        private void Forget(long sequence)
        {
            _writers.TryRemove(sequence, out _);
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Transactions.TransactionCoordinator.GatedJournalLog value)
            {
                _ = value;
            }
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Transactions.TransactionCoordinator _target;

        public DebugView(global::Assimalign.Cohesion.Database.Transactions.TransactionCoordinator value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Transactions.TransactionManager Manager => _target.Manager;
        public global::Assimalign.Cohesion.Database.Transactions.LockManager LockManager => _target.LockManager;
        public global::Assimalign.Cohesion.Database.Transactions.RecordSpaceVersionStore VersionStore => _target.VersionStore;
    }
}
