using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// One statement of a session: an OQL statement or a collection or document operation. It owns its
/// transaction context (the session's explicit transaction's, or an autocommit context of its own),
/// the hold it keeps on the session and its admission into the explicit transaction, until it
/// completes or is aborted. Every statement has a session (owner decision 32 of 2026-10-06).
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("DocumentOperation")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentOperation.DebugView))]
internal sealed class DocumentOperation
{
    private readonly DocumentDatabase _database;
    private readonly DocumentDatabaseSession _session;
    private readonly DocumentDatabaseTransaction? _transaction;
    private readonly TransactionContext _context;
    private readonly SemaphoreSlim _completionGate = new(1, 1);
    private TransactionContext? _snapshotPin;
    private int _finished;
    private DocumentAggregateMemory? _statementMemory;
    private TransactionSavepoint? _start;
    private bool _beganAgain;

    /// <summary>Initializes a new instance of the <see cref="DocumentOperation"/> class.</summary>
    /// <param name="database">The database the statement runs on.</param>
    /// <param name="session">
    /// The session the statement holds, which the operation releases when it finishes.
    /// </param>
    /// <param name="context">The transaction context the statement runs under.</param>
    /// <param name="transactionStart">The instant captured before the transaction began.</param>
    /// <param name="transaction">The explicit transaction that admitted the statement, or null for autocommit.</param>
    internal DocumentOperation(DocumentDatabase database, DocumentDatabaseSession session, TransactionContext context, DocumentDatabaseTransaction? transaction, DateTimeOffset transactionStart)
    {
        _database = database;
        _session = session;
        Context = context;
        _context = context;
        _transaction = transaction;
        TransactionStart = transactionStart;
    }

    internal DocumentDatabaseSession Session => _session;

    // Evaluators that read prepared inputs need the statement that owns them.
    internal bool HasPreparedInputs => _statementMemory is { SpatialShapes: not null } or { InLists: not null };

    internal IReadOnlyDictionary<OqlInExpression, DocumentInList?>? InLists => _statementMemory?.InLists;

    // Forward the unused statement grant to index maintenance without
    // allocating an evaluator or exposing engine types to the catalog.
    internal long RemainingStatementMemory => _statementMemory?.Remaining ?? _database.Engine.EngineOptions.StatementMemoryBudget;

    internal DocumentAggregateMemory GetStatementMemory(CancellationToken cancellationToken)
        => _statementMemory ??= new DocumentAggregateMemory(_database.Engine.EngineOptions.StatementMemoryBudget, cancellationToken);

    internal DateTimeOffset TransactionStart { get; }

    // Reads a document of the statement and parses it. One parse serves its condition, its projection
    // and its sort keys, which borrow the content until the caller disposes the document.
    internal JsonDocument ReadDocument(DocumentCatalogEntry entry, out ReadOnlyMemory<byte> content,
        Action<long>? reserve = null, CancellationToken cancellationToken = default)
    {
        _session.LastQueryDocumentsRead++;
        content = _database.DataStorage.ReadContent(DocumentDatabase.Content(entry));
        return ParseContent(content, reserve, cancellationToken);
    }

    // The reservation, when there is one, pays for the parsed document before it exists.
    internal JsonDocument ParseContent(ReadOnlyMemory<byte> content, Action<long>? reserve = null, CancellationToken cancellationToken = default)
    {
        _session.LastQueryDocumentsParsed++;
        try
        {
            if (reserve is not null) { DocumentImage.ReserveJson(content, cancellationToken, reserve); }
            return JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 128 });
        }
        catch (JsonException error)
        {
            throw DocumentStorage.InvalidContent(error.Message);
        }
    }

    internal TransactionContext Context { get; private set; }

    internal async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        if (_transaction?.IsolationLevel == IsolationLevel.ReadCommitted)
        {
            // Capture the pin before the statement snapshot. An earlier writer
            // may commit while the operation is open, so the refreshing transaction
            // context alone cannot preserve the statement's original horizon.
            _snapshotPin = await _database.Coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false);
            Context = _context.PinStatementSnapshot();
        }
    }

    /// <summary>
    /// Takes the writer lock of the database for the next write of the statement. If the snapshot of the statement
    /// misses the last writer, this marks the point to which <see cref="BeginAgainAsync"/> takes its writes back. The
    /// lock is older than the mark, so it stays.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task that completes when the statement holds the lock.</returns>
    internal async ValueTask LockWriterAsync(CancellationToken cancellationToken)
    {
        if (await _database.LockWriterAsync(Context, cancellationToken).ConfigureAwait(false) || _start is not null
            || (_transaction is not null && _transaction.IsolationLevel != IsolationLevel.ReadCommitted)) { return; }
        _start = await _database.Coordinator.CreateSavepointAsync(_context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets whether the statement may begin again after a failure.
    /// </summary>
    /// <param name="error">The failure.</param>
    /// <returns>True for the first write conflict of a statement that is marked and not ended.</returns>
    internal bool CanBeginAgain(Exception error) => _start is not null && !_beganAgain && !TransactionHasEnded
        && Context.State == TransactionState.Active && DatabaseTransactionAbortedException.IsWriteConflict(error);

    /// <summary>
    /// Takes the writes of the statement back and gives it a new snapshot and a new memory budget.
    /// </summary>
    /// <returns>A task that completes when the statement can run again.</returns>
    internal async ValueTask BeginAgainAsync()
    {
        // The disposal of the session can end the statement at the same time.
        await _completionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            EnsureActive();
            _beganAgain = true;
            await _database.Coordinator.RollbackToSavepointAsync(_context, _start!, CancellationToken.None).ConfigureAwait(false);
            _statementMemory?.Clear();
            _statementMemory = null;
            Context = _context.PinCommittedSnapshot();
        }
        finally { _completionGate.Release(); }
    }

    internal void EnsureActive()
    {
        _database.EnsureNotDisposed();
        _database.ThrowIfOffline();
        _session.ThrowIfNotOpen();
        if (Context.State != TransactionState.Active || Volatile.Read(ref _finished) != 0) { throw Ended(); }
    }

    private static DatabaseException Ended() => DatabaseException.CreateDocumentsFailure("CK04002", ErrorMessages.DocumentOperationEnsureActiveDatabase);

    // Another thread can roll the transaction back while the statement runs. That counts from its start: the kernel
    // keeps the transaction active while it takes back what it wrote, and the statement then finds fewer documents,
    // or older ones. EnsureActive runs for every document and only looks at the state, without a lock.
    private bool TransactionHasEnded => _transaction is { AcceptsStatements: false } && !TransactionCoordinator.IsPartialUndoPending(_context);

    /// <summary>
    /// Gets the error of a failed statement whose transaction, session or database another thread ended while it
    /// ran. Its own failure then only says what the content taken back made of it.
    /// </summary>
    /// <param name="error">The statement's failure.</param>
    /// <returns>The error that reports the end, or null when <paramref name="error"/> stands.</returns>
    internal Exception? FindEnd(Exception error)
    {
        if ((!TransactionHasEnded && !_database.IsClosed && _session.State != SessionState.Closed)
            || TransactionCoordinator.IsPartialUndoPending(_context) || DatabaseFailure.StaysTrueAfterEnd(error))
        {
            return null;
        }
        try { EnsureActive(); }
        catch (Exception end) when (end is ObjectDisposedException or DatabaseException) { return DatabaseFailure.ReportEnd(end, error); }
        return DatabaseFailure.ReportEnd(Ended(), error);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask CompleteAsync()
    {
        await _completionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // A result is complete only if its transaction has not begun to end.
            EnsureActive();
            if (TransactionHasEnded) { throw Ended(); }
            bool committed = false;
            try
            {
                if (_transaction is null)
                {
                    await _database.Coordinator.CommitAsync(_context).ConfigureAwait(false);
                    committed = true;
                }
                else if (_start is not null)
                {
                    await _database.Coordinator.ReleaseSavepointAsync(_context, _start).ConfigureAwait(false);
                }
            }
            finally
            {
                try { await FinishAsync().ConfigureAwait(false); }
                catch (Exception error) when (committed && error is not OutOfMemoryException)
                {
                    // A durable success must reach the caller so a retry cannot apply it twice.
                    DocumentDatabaseEventSource.Log.StatementCleanupFailed(_database.Name, error);
                }
            }
        }
        finally { _completionGate.Release(); }
    }

    /// <summary>Ends a failed or abandoned operation, rolling back the transaction it ran in.</summary>
    /// <param name="cause">The failure the caller observed, or why the operation was abandoned.</param>
    internal async ValueTask AbortAsync(Exception cause)
    {
        // Session disposal and the failing operation's catch path can both
        // arrive here. Only one path may perform logical rollback and release
        // the snapshot pin; the second observes the ended transaction context.
        await _completionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                if (_transaction is not null)
                {
                    // Document storage cannot undo one statement of a transaction, so a failed
                    // statement aborts its whole explicit transaction, which records the cause
                    // and refuses later statements until the caller rolls back (#1225).
                    await _transaction.AbortForFailedStatementAsync(cause).ConfigureAwait(false);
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

        // The statement ends its admission into the explicit transaction and its hold on the session.
        _statementMemory?.Clear();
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
        public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentOperation value)
        {
            _ = value;
        }
    }
}
