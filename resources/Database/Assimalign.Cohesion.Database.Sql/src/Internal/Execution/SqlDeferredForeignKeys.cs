using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Each distinct key has one indexed parent check and a set of live referencing row versions.
// Key and row changes publish in the physical statement bracket. The same before-images
// compensate failed result preparation, ROLLBACK TO and full rollback.
[DebuggerDisplay("SqlDeferredForeignKeys")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlDeferredForeignKeys
{
    // A marker may consume every key while retaining a mode override. Its undo record
    // owns the queue until transaction end. A weak value lets an ended transaction handle
    // remain reachable without retaining any keys, catalog bindings, or mode history.
    private static ConditionalWeakTable<TransactionContext, WeakReference<SqlDeferredForeignKeys>>? _registrations;
    private readonly Func<CancellationToken, ValueTask> _validate;
    private readonly long _budget;
    private long _charged;
    private Dictionary<SqlCatalogConstraint, bool> _modes = [];
    private bool? _all;
    private readonly Dictionary<(SqlCatalogConstraint, IndexKey), Entry> _pending = [];

    private readonly SqlPlanExecutor _executor;
    private readonly TransactionContext _transaction;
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
        if (!HasPending) { return; }
        try
        {
            await ValidateAsync(_executor, new SqlStatementContext(_transaction.Current ?? _transaction, _coordinator),
                null, cancellationToken).ConfigureAwait(false);
        }
        catch (TransactionDeadlockException error) { throw SqlExecutionException.Deadlock(error); }
        catch (TransactionAbortedException error) { throw DatabaseTransactionAbortedException.CreateEngineAbort(SqlDatabaseTransaction.AbortedCode, error); }
    }

    internal bool HasPending => _pending.Count != 0;
    internal int PendingKeyCount => _pending.Count;
    internal bool SkipRecordingForTest { get; set; }
    internal bool SkipChargeForTest { get; set; }

    internal bool IsDeferred(SqlCatalogConstraint constraint)
        => constraint.IsDeferrable && (_modes.TryGetValue(constraint, out bool value) ? value : _all ?? constraint.InitiallyDeferred);

    private void CheckBudget(SqlStatementContext statement, long additional)
    {
        if (SkipChargeForTest) { return; }
        if (additional > _budget - _charged ||
            _charged + additional > statement.Metrics.RemainingHashMemory(_budget, _charged + additional))
        {
            throw SqlExecutionException.DeferredForeignKeyBudget(_budget);
        }
    }

    internal bool ChangeWitness(SqlStatementContext statement, SqlBoundReference reference, SqlLiveIndex index,
        IndexKey key, object? offendingValue, ulong location, bool add, CancellationToken cancellationToken)
    {
        if (SkipRecordingForTest) { return false; }
        var identity = (reference.Constraint, key);
        _pending.TryGetValue(identity, out var found);
        if ((found?.Rows.Contains(location) ?? false) == add) { return false; }

        // Before-images remain in the transaction ledger until rollback or end, even after
        // IMMEDIATE consumes a group. Charge the ledger, hash-table growth and key ownership.
        long cost = 256L + key.Length + (found is null ? 512L : 0);
        CheckBudget(statement, cost);
        var entry = found ?? new Entry(reference, index, key, offendingValue);
        Change(statement, cost, () => Set(!add), () => Set(add), cancellationToken);
        return true;

        void Set(bool present)
        {
            if (present)
            {
                entry.Rows.Add(location);
                _pending[identity] = entry;
            }
            else
            {
                entry.Rows.Remove(location);
                if (entry.Rows.Count == 0) { _pending.Remove(identity); }
            }
        }
    }

    internal async ValueTask ValidateAsync(SqlPlanExecutor executor, SqlStatementContext statement,
        IReadOnlyCollection<SqlCatalogConstraint>? selected, CancellationToken cancellationToken = default)
    {
        // A read-committed transaction holds the purge horizon at its own sequence. If an
        // older writer is still active, keep its versions through discovery and the row wait.
        // A fixed snapshot already holds that floor. The pin supplies no visibility rules.
        var pin = HasPending && statement.Transaction.IsolationLevel == IsolationLevel.ReadCommitted &&
            statement.Snapshot.Minimum < statement.Transaction.Sequence
            ? await statement.Coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            foreach (var entry in _pending.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (selected is null || selected.Contains(entry.Reference.Constraint))
                {
                    await executor.ValidateDeferredKeyAsync(entry.Reference, entry.Index, entry.Key,
                        entry.OffendingValue, statement, cancellationToken).ConfigureAwait(false);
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

    internal async ValueTask SetModeAsync(SqlStatementContext statement,
        IReadOnlyCollection<SqlCatalogConstraint>? selected, bool deferred, CancellationToken cancellationToken = default)
    {
        if (!deferred) { await ValidateAsync(_executor, statement, selected, cancellationToken).ConfigureAwait(false); }
        cancellationToken.ThrowIfCancellationRequested();
        // Compute the grant before allocating a before-image proportional to named modes
        // or pending entries. Repeated identical SET commands retain no history.
        bool unchanged = selected is not null || _all == deferred && _modes.Count == 0;
        if (selected is not null)
        {
            foreach (var constraint in selected) { unchanged &= !constraint.IsDeferrable || IsDeferred(constraint) == deferred; }
        }
        if (unchanged) { return; }
        int removedCount = 0;
        if (!deferred)
        {
            foreach (var pair in _pending) { if (selected is null || selected.Contains(pair.Key.Item1)) { removedCount++; } }
        }
        long cost = 320L + 96L * (_modes.Count + (selected?.Count ?? 0)) + 96L * removedCount;
        CheckBudget(statement, cost);
        var previous = _modes;
        bool? priorAll = _all;
        var next = selected is null ? [] : new Dictionary<SqlCatalogConstraint, bool>(_modes);
        if (selected is not null)
        {
            foreach (var constraint in selected) { if (constraint.IsDeferrable) { next[constraint] = deferred; } }
        }
        var removed = new KeyValuePair<(SqlCatalogConstraint, IndexKey), Entry>[removedCount];
        if (removedCount != 0)
        {
            int position = 0;
            foreach (var pair in _pending) { if (selected is null || selected.Contains(pair.Key.Item1)) { removed[position++] = pair; } }
        }
        Change(statement, cost, () =>
        {
            _all = priorAll;
            _modes = previous;
            foreach (var pair in removed) { _pending[pair.Key] = pair.Value; }
        }, () =>
        {
            if (selected is null) { _all = deferred; }
            _modes = next;
            foreach (var pair in removed) { _pending.Remove(pair.Key); }
        }, cancellationToken);
    }

    private void Change(SqlStatementContext statement, long cost, Action restore, Action apply, CancellationToken cancellationToken)
    {
        long previous = _charged;
        statement.Coordinator.ApplyMemoryChange(statement.Transaction, new BeforeImage(() =>
        {
            restore();
            _charged = previous;
            _transaction.BeforeCommit = HasPending ? _validate : null;
        }), () =>
        {
            if (!SkipChargeForTest) { _charged += cost; }
            apply();
            _transaction.BeforeCommit = HasPending ? _validate : null;
            return true;
        }, cancellationToken);
    }

    private sealed class Entry
    {
        public Entry(SqlBoundReference reference, SqlLiveIndex index, IndexKey key, object? offendingValue)
        {
            Reference = reference;
            Index = index;
            Key = key;
            OffendingValue = offendingValue;
        }

        public SqlBoundReference Reference { get; }
        public SqlLiveIndex Index { get; }
        public IndexKey Key { get; }
        public object? OffendingValue { get; }
        public HashSet<ulong> Rows { get; } = [];
    }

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
