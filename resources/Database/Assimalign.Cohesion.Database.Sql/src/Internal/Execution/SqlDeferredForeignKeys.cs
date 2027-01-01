using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// A write under a deferred constraint leaves a check in the transaction's undo ledger: the location of
// the child row, or of the parent row that lost its key. The ledger moves old checks to a temporary file
// with the undo and drops the checks of a failed statement and of ROLLBACK TO. This object holds the
// modes. COMMIT and SET CONSTRAINTS IMMEDIATE read the checks back, the location says what each
// one asks for.
[DebuggerDisplay("SqlDeferredForeignKeys")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlDeferredForeignKeys
{
    // Finds the object of a transaction. The undo record of a mode change keeps it alive until the
    // first check arms BeforeCommit. A weak value lets an ended transaction handle remain reachable
    // without its catalog bindings and mode history.
    private static ConditionalWeakTable<TransactionContext, WeakReference<SqlDeferredForeignKeys>>? _registrations;
    private const int batchSize = 64;
    private readonly Func<CancellationToken, ValueTask> _validate;
    private readonly long _budget;
    private long _charged;
    private Dictionary<SqlCatalogConstraint, Mode> _modes = [];
    private Mode? _all;
    // The adapter of each constraint and side. A rollback leaves it, and another session can then change a
    // table, so a check of the new version gets a new adapter.
    private readonly Dictionary<(SqlCatalogConstraint Constraint, bool IsParentRemoval), SqlDeferredForeignKeyCheck> _checks = [];

    private readonly SqlPlanExecutor _executor;
    private readonly TransactionContext _transaction;
    // The snapshot of the latest check. A statement that began again has a newer one than its transaction.
    private TransactionSnapshot? _snapshot;
    private readonly TransactionCoordinator _coordinator;

    internal SqlDeferredForeignKeys(long budget, SqlPlanExecutor executor, TransactionContext transaction,
        TransactionCoordinator coordinator)
    {
        _budget = budget;
        _executor = executor;
        _transaction = transaction;
        _coordinator = coordinator;
        _validate = ValidateBeforeCommitAsync;
        var registrations = LazyInitializer.EnsureInitialized(ref _registrations, static () => new());
        registrations.AddOrUpdate(transaction.Current ?? transaction, new WeakReference<SqlDeferredForeignKeys>(this));
    }

    internal static SqlDeferredForeignKeys? Find(TransactionContext context)
    {
        if (context.BeforeCommit?.Target is SqlDeferredForeignKeys pending) { return pending; }
        return _registrations?.TryGetValue(context.Current ?? context, out var registration) == true && registration.TryGetTarget(out var queue)
            ? queue : null;
    }

    internal static void ReplaceContext(TransactionContext previous, TransactionContext replacement)
    {
        if (_registrations?.TryGetValue(previous, out var registration) == true)
        {
            _registrations.AddOrUpdate(replacement, registration);
            _registrations.Remove(previous);
        }
    }

    // The callback owns only the transaction and a fresh validation executor. Keeping
    // a write statement's executor here would retain its subqueries and staged results.
    private async ValueTask ValidateBeforeCommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ValidateAsync(_executor, new SqlStatementContext(_transaction.Current ?? _transaction, _coordinator, snapshot: _snapshot),
                null, cancellationToken).ConfigureAwait(false);
        }
        catch (TransactionDeadlockException error) { throw SqlExecutionException.Deadlock(error); }
        catch (TransactionAbortedException error) { throw DatabaseTransactionAbortedException.CreateEngineAbort(SqlDatabaseTransaction.AbortedCode, error); }
    }

    internal bool SkipRecordingForTest { get; set; }
    internal bool SkipChargeForTest { get; set; }

    internal bool IsDeferred(SqlCatalogConstraint constraint)
        => constraint.IsDeferrable && (_modes.TryGetValue(constraint, out var mode) ? mode.IsDeferred : _all?.IsDeferred ?? constraint.InitiallyDeferred);

    // Every check of the constraint before this position in the ledger has passed.
    private long PassedTo(SqlCatalogConstraint constraint)
        => _modes.TryGetValue(constraint, out var mode) ? mode.PassedTo : _all?.PassedTo ?? 0;

    internal void Record(SqlStatementContext statement, SqlBoundReference reference, bool isParentRemoval, SqlRowId row,
        ReadOnlyMemory<byte> key = default)
    {
        if (SkipRecordingForTest) { return; }
        var identity = (reference.Constraint, isParentRemoval);
        if (!_checks.TryGetValue(identity, out var check) || !ReferenceEquals(check.Reference.Child, reference.Child) ||
            !ReferenceEquals(check.Reference.Parent, reference.Parent))
        { _checks[identity] = check = new SqlDeferredForeignKeyCheck(reference, isParentRemoval); }
        _snapshot = statement.Transaction.IsolationLevel == IsolationLevel.ReadCommitted ? null : statement.Snapshot;
        statement.Coordinator.VersionStore.RecordIndexEntryCreated(statement.Transaction.Sequence, check, key, row.Number);
        _transaction.BeforeCommit = _validate;
    }

    internal async ValueTask ValidateAsync(SqlPlanExecutor executor, SqlStatementContext statement,
        HashSet<SqlCatalogConstraint>? selected, CancellationToken cancellationToken = default)
    {
        long position = FindFirst(selected);
        if (position == long.MaxValue) { return; }
        // A read-committed transaction holds the purge horizon at its own sequence. If an
        // older writer is still active, keep its versions through discovery and the row wait.
        // A fixed snapshot already holds that floor. The pin supplies no visibility rules.
        var pin = statement.Transaction.IsolationLevel == IsolationLevel.ReadCommitted &&
            statement.Snapshot.Minimum < statement.Transaction.Sequence
            ? await statement.Coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            var parents = new Dictionary<SqlCatalogConstraint, SqlDeferredParentKeys>();
            var checks = new (SqlDeferredForeignKeyCheck Index, ulong Location, long Position)[batchSize];
            var rows = new List<SqlDeferredForeignKeyRow>(batchSize);
            for (long end = GetEnd(statement.Transaction); position < end;)
            {
                // Another thread can roll the transaction back at any time. It waits for this read, which
                // takes the checks and the keys of their rows out. The search for the parents can wait
                // for a lock, so it comes after.
                rows.Clear();
                statement.Coordinator.ReadOwnWrites(statement.Transaction, () =>
                {
                    ReadOnlyMemory<byte>[]? keys = null;
                    foreach (var pair in _checks)
                    {
                        var check = pair.Value;
                        if ((check.IsParentRemoval ? check.Reference.Parent : check.Reference.Child).ClusteredIndex is null) { continue; }
                        keys = new ReadOnlyMemory<byte>[batchSize];
                        break;
                    }
                    int count = Read(statement.Transaction, ref position, checks, keys);
                    int index = -1;
                    foreach (var (check, location, recorded) in checks.AsSpan(0, count))
                    {
                        index++;
                        var constraint = check.Reference.Constraint;
                        if (!IsPending(constraint, recorded, selected)) { continue; }
                        if (!parents.TryGetValue(constraint, out var parent))
                        { parents.Add(constraint, parent = executor.BindDeferredParent(check.Reference, statement)); }
                        if (executor.ReadDeferredRow(parent, check.IsParentRemoval, new SqlRowId(location), cancellationToken,
                            keys is null ? default : keys[index].Span) is { } row) { rows.Add(row); }
                    }
                    return count;
                }, cancellationToken);
                foreach (var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await executor.ValidateDeferredAsync(row, statement, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (pin?.State == TransactionState.Active && !statement.Coordinator.IsStorageOffline)
            {
                await statement.Coordinator.RollbackAsync(pin, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    // A constraint in immediate mode has nothing pending: its checks ran when the mode changed.
    private bool IsPending(SqlCatalogConstraint constraint, long recorded, HashSet<SqlCatalogConstraint>? selected)
        => recorded >= PassedTo(constraint) && IsDeferred(constraint) && (selected is null || selected.Contains(constraint));

    // Where the oldest check can be that a validation has to read.
    private long FindFirst(HashSet<SqlCatalogConstraint>? selected)
    {
        long first = long.MaxValue;
        foreach (var (constraint, _) in _checks.Keys)
        {
            if (IsPending(constraint, long.MaxValue, selected)) { first = Math.Min(first, PassedTo(constraint)); }
        }
        return first;
    }

    private long GetEnd(TransactionContext transaction) => _coordinator.VersionStore.GetLedgerPosition(transaction.Sequence);

    private int Read(TransactionContext transaction, ref long position,
        Span<(SqlDeferredForeignKeyCheck Index, ulong Location, long Position)> checks, Span<ReadOnlyMemory<byte>> keys = default)
    {
        try { return _coordinator.VersionStore.ReadIndexEntriesCreated(transaction.Sequence, ref position, checks, keys); }
        catch (StorageTempException exception) { throw SqlSpilledResultSet.Translate(exception); }
    }

    internal int CountPendingForTest()
    {
        int pending = 0;
        long position = FindFirst(null);
        var checks = new (SqlDeferredForeignKeyCheck Index, ulong Location, long Position)[batchSize];
        var transaction = _transaction.Current ?? _transaction;
        while (position < GetEnd(transaction))
        {
            foreach (var (check, _, recorded) in checks[..Read(transaction, ref position, checks)])
            {
                if (IsPending(check.Reference.Constraint, recorded, null)) { pending++; }
            }
        }
        return pending;
    }

    internal async ValueTask SetModeAsync(SqlStatementContext statement,
        HashSet<SqlCatalogConstraint>? selected, bool deferred, CancellationToken cancellationToken = default)
    {
        if (!deferred) { await ValidateAsync(_executor, statement, selected, cancellationToken).ConfigureAwait(false); }
        cancellationToken.ThrowIfCancellationRequested();
        // Compute the grant before allocating a before-image proportional to named modes.
        // Repeated identical SET commands retain no history.
        bool unchanged = selected is not null || _all?.IsDeferred == deferred;
        if (selected is null)
        {
            foreach (var mode in _modes.Values) { unchanged &= mode.IsDeferred == deferred; }
        }
        else
        {
            foreach (var constraint in selected) { unchanged &= !constraint.IsDeferrable || IsDeferred(constraint) == deferred; }
        }
        if (unchanged) { return; }
        long cost = 320L + 96L * (_modes.Count + (selected?.Count ?? 0));
        CheckBudget(statement, cost);
        var modes = _modes;
        var all = _all;
        long charged = _charged;
        // Checks that passed never run again. A constraint that becomes deferred keeps its position,
        // because immediate mode left no check since.
        long passed = GetEnd(statement.Transaction);
        var next = selected is null && !deferred ? [] : new Dictionary<SqlCatalogConstraint, Mode>(modes);
        foreach (var constraint in selected ?? [.. next.Keys])
        {
            if (constraint.IsDeferrable) { next[constraint] = new Mode(deferred, deferred ? PassedTo(constraint) : passed); }
        }

        statement.Coordinator.ApplyMemoryChange(statement.Transaction, new BeforeImage(() => (_all, _modes, _charged) = (all, modes, charged)), () =>
        {
            if (!SkipChargeForTest) { _charged += cost; }
            if (selected is null) { _all = new Mode(deferred, deferred ? all?.PassedTo ?? 0 : passed); }
            _modes = next;
            return true;
        }, cancellationToken);
    }

    private void CheckBudget(SqlStatementContext statement, long additional)
    {
        if (SkipChargeForTest) { return; }
        if (additional > _budget - _charged ||
            _charged + additional > statement.Metrics.RemainingHashMemory(_budget, _charged + additional))
        {
            throw SqlExecutionException.ConstraintModeBudget(_budget);
        }
    }

    private readonly record struct Mode(bool IsDeferred, long PassedTo);

    [DebuggerDisplay("Deferred foreign key before-image")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private sealed class BeforeImage : RecordVersionIndex
    {
        private readonly Action _restore;
        internal BeforeImage(Action restore) => _restore = restore;
        protected override void OnStatementRolledBackCore() => _restore();
        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;
        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

        private sealed class DebugView { public DebugView(BeforeImage value) { _ = value; } }
    }

    private sealed class DebugView { public DebugView(SqlDeferredForeignKeys value) { _ = value; } }
}
