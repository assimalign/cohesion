using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Internal;

/// <summary>
/// One blob operation of a session: a container operation, or a blob operation or stream of a
/// container bound to the session. It owns its transaction context (the session's explicit
/// transaction's, or an autocommit context of its own), the hold it keeps on the session and its
/// admission into the explicit transaction, until it completes or is aborted. A stream's operation
/// lasts until the stream is disposed. Every operation has a session (owner decision 32 of
/// 2026-10-06).
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("BlobOperation")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Blob.Internal.BlobOperation.DebugView))]
internal sealed class BlobOperation
{
    private readonly BlobDatabase _database;
    private readonly BlobDatabaseSession _session;
    private readonly BlobDatabaseTransaction? _transaction;
    private readonly TransactionContext _context;
    private readonly SemaphoreSlim _completionGate = new(1, 1);
    private TransactionContext? _snapshotPin;
    private int _finished;
    private bool _isUpload;

    /// <summary>Initializes a new instance of the <see cref="BlobOperation"/> class.</summary>
    /// <param name="database">The database the operation runs on.</param>
    /// <param name="session">
    /// The session the operation holds, which the operation releases when it finishes.
    /// </param>
    /// <param name="context">The transaction context the operation runs under.</param>
    /// <param name="transaction">The explicit transaction that admitted the operation, or null for autocommit.</param>
    internal BlobOperation(BlobDatabase database, BlobDatabaseSession session, TransactionContext context, BlobDatabaseTransaction? transaction)
    {
        _database = database;
        _session = session;
        Context = context;
        _context = context;
        _transaction = transaction;
    }

    internal TransactionContext Context { get; private set; }

    internal async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        if (_transaction?.IsolationLevel == IsolationLevel.ReadCommitted)
        {
            // Capture the pin before the statement snapshot. An earlier writer
            // may commit while the stream is open, so the refreshing transaction
            // context alone cannot preserve the statement's original horizon.
            _snapshotPin = await _database.Coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false);
            Context = _context.PinStatementSnapshot();
        }
    }

    internal void MarkUpload() => _isUpload = true;

    /// <summary>
    /// Gets whether the operation keeps the snapshot its explicit transaction took at its begin. It then has to
    /// check that nobody else changed what it writes since, after it took the lock.
    /// </summary>
    internal bool KeepsSnapshot => _transaction is not null && _transaction.IsolationLevel != IsolationLevel.ReadCommitted;

    /// <summary>
    /// Locks a blob that the operation writes or deletes, and sees what is committed by then.
    /// </summary>
    /// <param name="container">The name of the container.</param>
    /// <param name="blob">The name of the blob.</param>
    /// <param name="cancellationToken">Observed while the operation waits.</param>
    /// <returns>A task that completes once the operation holds the lock.</returns>
    internal async ValueTask LockBlobAsync(string container, string blob, CancellationToken cancellationToken)
    {
        await _database.LockBlobAsync(Context, container, blob, cancellationToken).ConfigureAwait(false);
        SeeCommitted();
    }

    /// <summary>
    /// Locks a container that the operation creates or drops, and sees what is committed by then.
    /// </summary>
    /// <param name="container">The name of the container.</param>
    /// <param name="cancellationToken">Observed while the operation waits.</param>
    /// <returns>A task that completes once the operation holds the lock.</returns>
    internal async ValueTask LockContainerAsync(string container, CancellationToken cancellationToken)
    {
        await _database.LockContainerAsync(Context, container, cancellationToken).ConfigureAwait(false);
        SeeCommitted();
    }

    /// <summary>
    /// Locks the database, and sees what is committed by then.
    /// </summary>
    /// <param name="cancellationToken">Observed while the operation waits.</param>
    /// <returns>A task that completes once the operation holds the lock.</returns>
    internal async ValueTask LockDatabaseAsync(CancellationToken cancellationToken)
    {
        await _database.LockDatabaseAsync(Context, cancellationToken).ConfigureAwait(false);
        SeeCommitted();
    }

    // The writer this operation waited for has committed after the operation began. The operation has read
    // nothing yet, and nobody can change what it locked until it ends, so with this snapshot it cannot meet a
    // version it does not see. The snapshot of the begin, or the pin, still keeps every version this one needs.
    private void SeeCommitted()
    {
        if (!KeepsSnapshot) { Context = _context.PinCommittedSnapshot(); }
    }

    /// <summary>
    /// Gets whether the operation or its transaction has ended, also on another thread. An explicit transaction
    /// and the disposal of the database count from their start: the kernel keeps a transaction active while it
    /// takes back what the transaction wrote.
    /// </summary>
    internal bool HasEnded => _transaction is { AcceptsOperations: false } || _database.IsClosed
        || Context.State != TransactionState.Active || Volatile.Read(ref _finished) != 0;

    internal void EnsureActive()
    {
        _database.EnsureNotDisposed();

        // A blob stream checks here before every read and write, and an upload before its
        // completion: an offline database refuses them with its coded error (#1243).
        _database.ThrowIfOffline();
        _session.ThrowIfNotOpen();
        if (HasEnded)
        {
            if (_isUpload) { throw _database.TranslateFailure(new BlobUploadException(ErrorMessages.UploadTransactionInactive)); }
            throw DatabaseException.CreateBlobFailure("CK04002", ErrorMessages.OperationTransactionInactive);
        }
    }

    /// <summary>
    /// Translates a failure the operation's stream observed the way every other operation's
    /// failure is translated: the offline storage's coded refusal (#1243), or the area root's
    /// exception for a kernel failure such as the upload's unconfirmed commit.
    /// </summary>
    /// <param name="error">The failure to translate.</param>
    /// <returns>The translated failure, or <paramref name="error"/> itself.</returns>
    internal Exception TranslateFailure(Exception error) => _database.TranslateFailure(error);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask CompleteAsync()
    {
        // A stream's disposal, its failure path and session disposal can all
        // arrive at completion or abort; the gate lets exactly one of them end
        // the operation, and the others observe the finished operation.
        await _completionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            EnsureActive();
            bool committed = false;
            try
            {
                if (_transaction is null)
                {
                    await _database.Coordinator.CommitAsync(_context).ConfigureAwait(false);
                    committed = true;
                }
            }
            finally
            {
                try { await FinishAsync().ConfigureAwait(false); }
                catch (Exception error) when (committed && error is not OutOfMemoryException)
                {
                    // A durable success must reach the caller so a retry cannot apply it twice.
                    BlobDatabaseEventSource.Log.StatementCleanupFailed(_database.Name, error);
                }
            }
        }
        finally { _completionGate.Release(); }
    }

    /// <summary>Ends a failed or abandoned operation, rolling back the transaction it ran in.</summary>
    /// <param name="cause">The failure the caller observed, or why the operation was abandoned.</param>
    internal async ValueTask AbortAsync(Exception cause)
    {
        await _completionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                if (_transaction is not null)
                {
                    // Blob storage cannot undo one operation of a transaction (an upload writes a
                    // physical bracket per 16 chunks), so a failed operation aborts its whole explicit
                    // transaction, which records the cause and refuses later operations until the
                    // caller rolls back (#1225).
                    await _transaction.AbortForFailedOperationAsync(cause).ConfigureAwait(false);
                }
                else if (Context.State == TransactionState.Active && !_database.IsOffline)
                {
                    // An offline database undoes nothing (#1243): the reopen's recovery aborts
                    // the operation's transaction.
                    await _database.Coordinator.RollbackAsync(_context).ConfigureAwait(false);
                }
            }
            finally
            {
                await FinishAsync().ConfigureAwait(false);
            }
        }
        finally { _completionGate.Release(); }
    }

    private async ValueTask FinishAsync()
    {
        try { await ReleaseSnapshotPinAsync().ConfigureAwait(false); }
        finally { Finish(); }
    }

    private void Finish()
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        // The operation ends its admission into the explicit transaction and its hold on the session.
        _session.ReleaseOperation(_transaction);
    }

    private async ValueTask ReleaseSnapshotPinAsync()
    {
        var pin = Interlocked.Exchange(ref _snapshotPin, null);
        _database.BeforeSnapshotPinRelease?.Invoke();
        if (pin?.State == TransactionState.Active && !_database.IsOffline)
        {
            await _database.Coordinator.RollbackAsync(pin).ConfigureAwait(false);
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Blob.Internal.BlobOperation value)
        {
            _ = value;
        }
    }
}
