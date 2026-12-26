using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Table rewrites and schema jobs share exclusive admission. A job may release
// the semaphore during a checkpoint wait while keeping its reservation.
[System.Diagnostics.DebuggerDisplay("SqlTableMaintenance")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlTableMaintenance
{
    private readonly SqlDatabase _database;
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private int _reserved;
    internal object LifecycleSync { get; } = new();
    private SqlTableRewrite? _rewrite;
    // Instance-local test observation at the final transaction cleanup boundary.
    internal Action? RewriteRolledBack { get; set; }
    internal bool RewriteCancellationRequested
    {
        get { lock (LifecycleSync) { return _rewrite?.IsCancellationRequested == true; } }
    }

    internal SqlTableMaintenance(SqlDatabase database) => _database = database;

    internal bool TryEnter(CancellationToken token)
    {
        if (!_applyGate.Wait(0, token)) { return false; }
        if (Volatile.Read(ref _reserved) == 0) { return true; }
        _applyGate.Release();
        return false;
    }

    internal void Release() => _applyGate.Release();

    internal void Suspend()
    {
        Volatile.Write(ref _reserved, 1);
        _applyGate.Release();
    }

    internal async Task ResumeAsync()
    {
        await _applyGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        Volatile.Write(ref _reserved, 0);
    }

    internal ValueTask RewriteAsync(SqlCatalogTable table, CancellationToken cancellationToken)
    {
        SqlTableRewrite? rewrite = null;
        lock (LifecycleSync)
        {
            ObjectDisposedException.ThrowIf(_database.IsClosed, _database);
            if (!TryEnter(cancellationToken))
            {
                throw new DatabaseObjectLockedException(_database.Name, _database.Name, "REWRITE TABLE");
            }
            IDisposable? admission = null;
            try
            {
                admission = _database.DdlInterlock.EnterApply(_database.Name);
                rewrite = new SqlTableRewrite(this, table, admission, cancellationToken);
                _rewrite = rewrite;
            }
            catch
            {
                // Preparation has not started; discard any constructor-owned resources.
                rewrite?.DiscardUnqueued();
                admission?.Dispose();
                _rewrite = null;
                _applyGate.Release();
                throw;
            }
        }
        // Never begin async lock preparation or register cancellation under admission.
        rewrite.StartPreparation();
        return new ValueTask(rewrite.Completion);
    }

    internal void QueueRewrite(SqlTableRewrite rewrite) => _database.Engine.ScheduleProvisioning(rewrite);

    internal void UnqueueRewrite(SqlTableRewrite rewrite) => _database.Engine.UnscheduleProvisioning(rewrite);

    internal Exception TranslateRewriteFailure(Exception failure) => _database.TranslateFailure(failure);

    internal void ReleaseRewrite()
    {
        lock (LifecycleSync)
        {
            _rewrite = null;
            _applyGate.Release();
        }
    }

    internal ValueTask StopRewriteAsync()
    {
        SqlTableRewrite? rewrite;
        lock (LifecycleSync) { rewrite = _rewrite; }
        return rewrite?.StopAsync() ?? ValueTask.CompletedTask;
    }

    internal async Task<TransactionContext> AcquireRewriteLockAsync(SqlCatalogTable table, CancellationToken cancellationToken)
    {
        TransactionContext transaction = await _database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        try
        {
            // Never put an external lock wait on the engine's single provisioning pump.
            // A configured engine lock timeout also bounds a caller holding the blocker.
            var timeout = _database.Engine.EngineOptions.LockTimeout;
            using var scope = timeout == TimeSpan.Zero ? null : _database.Coordinator.LockManager.EnterLockTimeout(timeout);
            // The shared definition lease precedes the sequence grants, which precede the old
            // table X grant; the worker reacquires only grants already held by this same owner
            // and waits for nothing. Catalog/storage latches are innermost.
            await SqlDdlInterlock.EnterDefinitionsAsync(_database.Coordinator.LockManager, transaction.Sequence,
                definition: false, _database.Name.ToString(), cancellationToken).ConfigureAwait(false);
            var owned = _database.Catalog.Sequences.Where(sequence => sequence.OwnerTableId == table.ObjectId).OrderBy(sequence => sequence.ObjectId).ToArray();
            foreach (var sequence in owned)
            {
                await _database.Coordinator.LockManager.AcquireAsync(transaction.Sequence,
                    LockResource.Object(sequence.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
            }
            await _database.Coordinator.LockManager.AcquireAsync(transaction.Sequence,
                LockResource.Object(table.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
            if (transaction.State != TransactionState.Active)
            { _database.Coordinator.LockManager.ReleaseAll(transaction.Sequence); throw new TransactionAbortedException(ErrorMessages.SequenceTransactionEnded); }
            if (_database.Catalog.Sequences.Any(sequence => sequence.OwnerTableId == table.ObjectId && !owned.Any(previous => previous.ObjectId == sequence.ObjectId)))
            { throw new SqlCatalogException("CS04067", ErrorMessages.SequenceChanged); }
            return transaction;
        }
        catch (Exception failure)
        {
            try { await RollbackRewriteAsync(transaction).ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            if (failure is TransactionLockTimeoutException) { throw SqlTimeoutException.Lock(failure, null); }
            if (failure is TransactionDeadlockException deadlock) { throw SqlExecutionException.Deadlock(deadlock); }
            throw;
        }
    }

    internal async Task RollbackRewriteAsync(TransactionContext? transaction)
    {
        if (transaction is { State: TransactionState.Active } && !_database.IsOffline)
        {
            await _database.Coordinator.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            RewriteRolledBack?.Invoke();
        }
    }

    internal async Task RunRewriteAsync(SqlCatalogTable table, TransactionContext transaction, CancellationToken cancellationToken)
    {
        long epoch = _database.TableReclamation.EnterStatement();
        var metrics = new SqlStatementMetrics();
        try
        {
            Exception? operationFailure = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var statement = new SqlStatementContext(transaction, _database.Coordinator, databaseName: _database.Name,
                    provisioningProgress: (processed, total) => _database.ReportProvisioning(
                        new DatabaseProvisioningProgress("RewriteTable", table.Name, 1, 1, true, processed, total)));
                metrics = statement.Metrics;
                var executor = new SqlPlanExecutor(_database.DataStorage, _database.Catalog, _database.IndexManager, _database.Definitions);
                await executor.RewriteTableAsync(table, statement, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                operationFailure = failure;
                throw;
            }
            finally
            {
                try
                {
                    await RollbackRewriteAsync(transaction).ConfigureAwait(false);
                }
                catch (Exception cleanupFailure) when (operationFailure is not null)
                {
                    throw new AggregateException(operationFailure, cleanupFailure);
                }
                finally { _database.ReportProvisioning(null); }
            }
        }
        catch (Exception failure) when (_database.TranslateFailure(failure, metrics.SelfCommits != 0) is var translated && !ReferenceEquals(failure, translated))
        {
            throw translated;
        }
        finally
        {
            _database.TableReclamation.ExitStatement(epoch);
            _database.TableReclamation.Request();
        }
    }

    private sealed class DebugView
    {
        public DebugView(SqlTableMaintenance value) { _ = value; }
    }
}
