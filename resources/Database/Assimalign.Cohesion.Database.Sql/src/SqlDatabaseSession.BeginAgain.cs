using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql;

// A statement that finds its row changed after its snapshot was captured begins again under a newer snapshot: a single
// statement, and a statement of a READ COMMITTED transaction. No row or count has left it by then, and none of its
// writes stay. The state lives in the session, because a local of the statement's own state machine would allocate on
// every statement.
public sealed partial class SqlDatabaseSession
{
    // Each lost row means that another statement committed. A statement that writes one row needs two tries. Deadlocks
    // have the same limit of their own, because a statement can alternate between the two.
    internal const int MaximumTries = 10;

    // The transaction the statement started in. Every try stays in it, also when it ended meanwhile.
    private SqlDatabaseTransaction? _statementTransaction;
    private int _tries;
    private int _deadlocks;
    private bool _deadlocked;
    private bool _mayBeginAgain;
    private bool _beginAgain;
    private bool _tryLost;
    private bool _holdsRow;
    private SqlWriteConflictException? _conflict;
    private TransactionContext? _waited;
    private LockStatementMark _firstMark;
    private LockStatementMark _tryMark;
    private TransactionSequence _tryOwner;

    /// <summary>
    /// Gets how often the last statement began again.
    /// </summary>
    internal int LastRepeats => _tries;

    /// <summary>
    /// Called before a statement that lost a row waits for it. Only tests set it.
    /// </summary>
    internal Func<Task>? ConflictFound { get; set; }

    private bool CanBeginAgain(Exception error, TransactionContext context)
        => (error is TransactionDeadlockException
                ? _deadlocks < MaximumTries - 1 && OpensTheCycle
                : _tries - _deadlocks < MaximumTries - 1 && SqlWriteConflictException.Find(error) is not null)
            && (_statementTransaction is null ? _mayBeginAgain : context.IsolationLevel == IsolationLevel.ReadCommitted)
            && context.State == TransactionState.Active && !_database.IsOffline && !TransactionCoordinator.IsPartialUndoPending(context);

    // A row that a statement keeps from an earlier try can close a cycle of locks, and either side can be the victim. The
    // cycle opens when the victim gives back what it locked. Only a lock from before the statement keeps it closed, so in
    // an explicit transaction a second deadlock in a row is the error.
    private bool OpensTheCycle => _holdsRow || !_deadlocked || _statementTransaction is null;

    // Only a statement that holds the session's admission calls this.
    private void StartTries()
    {
        _statementTransaction = CurrentTransaction;
        _tries = 0;
        _deadlocks = 0;
        _deadlocked = false;
        _tryLost = false;
        _holdsRow = false;
        _conflict = null;
    }

    private void EndTries() => _statementTransaction = null;

    // Runs between two tries. An auto-commit transaction waits in _waited, so nothing here may fail.
    private void PrepareTry()
    {
        _beginAgain = false;
        _tries++;
        PrepareRetry(CancellationToken.None);
    }

    private TransactionContext? TakeWaited()
    {
        var waited = _waited;
        _waited = null;
        return waited;
    }

    // Returns the mark of the first try, because a timeout releases the locks of every try.
    private LockStatementMark StartTry(TransactionContext context)
    {
        // A try after a changed definition can run in a new transaction.
        if (_tries == 0 || _tryOwner != context.Sequence)
        {
            _tryOwner = context.Sequence;
            _firstMark = _tryMark = _coordinator.LockManager.MarkStatement(context.Sequence);
        }
        return _firstMark;
    }

    private bool NoteLostTry(Exception error, SqlDatabaseTransaction transaction)
    {
        var context = transaction.Context;
        if (CanBeginAgain(error, context))
        {
            _conflict = SqlWriteConflictException.Find(error);
            return _tryLost = true;
        }
        // The statement fails, and its writes are undone. The rows it waited for go too, as its other locks do.
        if (_holdsRow && error is not OperationCanceledException && context.State == TransactionState.Active
            && !_database.IsOffline && !TransactionCoordinator.IsPartialUndoPending(context))
        {
            Forget();
        }
        return false;
    }

    private ValueTask EndTryAsync(TransactionContext? snapshotPin, TransactionContext context, CancellationToken cancellationToken)
        => _tryLost ? EndLostTryAsync(snapshotPin, context, cancellationToken) : ReleaseSnapshotPinAsync(snapshotPin);

    // The pin keeps the versions between the lost row and its latest one until the wait is over.
    private async ValueTask EndLostTryAsync(TransactionContext? snapshotPin, TransactionContext context, CancellationToken cancellationToken)
    {
        var conflict = _conflict;
        _conflict = null;
        _tryLost = false;
        try { await WaitForRowAsync(conflict, context, cancellationToken).ConfigureAwait(false); }
        finally { await ReleaseSnapshotPinAsync(snapshotPin).ConfigureAwait(false); }
        _beginAgain = true;
    }

    // Keeps the transaction of a single statement that begins again, because its locks are its place in the queue.
    // Otherwise the transaction rolls back.
    private async ValueTask EndAutoCommitTryAsync(TransactionContext context, Exception error, CancellationToken cancellationToken)
    {
        bool lost = CanBeginAgain(error, context);
        _mayBeginAgain = false;
        if (lost)
        {
            try { await WaitForRowAsync(SqlWriteConflictException.Find(error), context, cancellationToken).ConfigureAwait(false); }
            catch
            {
                await RollbackAutoCommitAsync(context).ConfigureAwait(false);
                throw;
            }
            // A database that was closed during the wait has no next try. The conflict stays the error.
            if (!_database.IsClosed)
            {
                _waited = context;
                _beginAgain = true;
                return;
            }
        }
        await RollbackAutoCommitAsync(context).ConfigureAwait(false);
    }

    // Locks the row that was lost and follows its replacements to the version that is current now. With that lock held,
    // no later statement can overtake this one.
    private async ValueTask WaitForRowAsync(SqlWriteConflictException? conflict, TransactionContext context, CancellationToken cancellationToken)
    {
        if (ConflictFound is { } found) { await found().ConfigureAwait(false); }
        cancellationToken.ThrowIfCancellationRequested();
        var locks = _coordinator.LockManager;
        var storage = _database.DataStorage;
        try
        {
            // The writes of the lost try are undone. Its locks go too: the transaction that has the row can need one of
            // them, a key for example. Only the rows that earlier tries waited for stay.
            locks.ReleaseSince(_tryMark);
            _deadlocked = conflict is null;
            if (conflict is null)
            {
                _deadlocks++;
                Forget();
                return;
            }
            var next = conflict.Row;
            while (next is { } row)
            {
                // Not both versions at once. A waiter that kept the old one would hold back everybody behind it, while a
                // new statement goes to the latest version at once, and so passes them all.
                locks.ReleaseSince(_tryMark);
                await locks.AcquireAsync(context.Sequence, row, conflict.Mode, cancellationToken).ConfigureAwait(false);
                _holdsRow = true;
                if (context.State != TransactionState.Active)
                {
                    // The end of the transaction may have released its locks before this one was granted.
                    locks.ReleaseAll(context.Sequence);
                    return;
                }
                cancellationToken.ThrowIfCancellationRequested();
                var (page, slot) = SqlRecordLocation.Unpack(row.EntryId);
                // Under the lock the deleter is final. Without a link the row is gone.
                next = storage.TryReadRecord(page, slot, row.ObjectId, out var record)
                    && SqlRowCodec.TryReadStamps(record.Span, row.ObjectId, out _, out var deleter) && deleter != TransactionSequence.None
                    && storage.RowVersionLinks.TryGet(row.EntryId, deleter, out ulong successor) ? LockResource.Entry(row.ObjectId, successor) : null;
            }
            _tryMark = locks.MarkStatement(context.Sequence);
        }
        // The next try holds nothing of this statement. A lock of an earlier statement can close the cycle again. The
        // deadlock is then the error of the statement.
        catch (TransactionDeadlockException)
        {
            _deadlocked = true;
            Forget();
        }
        // An ordinary cancellation keeps the locks of the transaction, as it does while the statement runs.
        catch (Exception exception) when (exception is TransactionLockTimeoutException
            || (_statementTimer?.IsCancellationRequested == true && !_statementCallerToken.IsCancellationRequested))
        {
            if (!_database.IsOffline) { Forget(); }
            throw;
        }
        // The transaction ended or the storage failed during the wait. The next try reports that as any statement does.
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException)) { }
    }

    // Gives back every lock of this statement, also the rows that it waited for.
    private void Forget()
    {
        _coordinator.LockManager.ReleaseSince(_firstMark);
        _tryMark = _firstMark;
        _holdsRow = false;
    }
}
