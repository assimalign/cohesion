using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph;

public sealed partial class GraphDatabase
{

    /// <summary>
    /// Starts one statement on a session: holds the session, admits the statement into the
    /// session's explicit transaction or begins an autocommit context, and pins a read-committed
    /// statement snapshot. A failure releases whatever the statement took.
    /// </summary>
    /// <param name="session">The session the statement runs on.</param>
    /// <param name="token">Cancellation token for the start.</param>
    /// <returns>The running statement.</returns>
    internal async ValueTask<GraphOperation> BeginOperationAsync(GraphDatabaseSession session, CancellationToken token)
    {
        ThrowIfDisposed();
        ThrowIfOffline();
        token.ThrowIfCancellationRequested();
        var explicitTransaction = session.EnterOperation();
        GraphOperation? operation = null;
        try
        {
            var transactionStart = explicitTransaction?.TransactionStart ?? (Engine.EngineOptions.TimeProvider ?? TimeProvider.System).GetUtcNow();
            var context = explicitTransaction?.Context ?? await Coordinator.BeginAsync(IsolationLevel.ReadCommitted, token).ConfigureAwait(false);
            operation = new GraphOperation(this, session, context, explicitTransaction, transactionStart);
            await operation.InitializeAsync(token).ConfigureAwait(false);
            session.Track(operation);
            return operation;
        }
        catch (Exception error)
        {
            var reported = TranslateFailure(error);
            if (operation is not null)
            {
                // The operation owns the session hold and the admission, and releases them as it ends.
                await operation.AbortAsync(reported).ConfigureAwait(false);
            }
            else
            {
                session.ReleaseOperation(explicitTransaction);
            }

            if (ReferenceEquals(reported, error)) { throw; }
            throw reported;
        }
    }

    internal async ValueTask<T> RunAsync<T>(GraphDatabaseSession session, Func<GraphOperation, ValueTask<T>> action, CancellationToken token)
    {
        var operation = await BeginOperationAsync(session, token).ConfigureAwait(false);
        try
        {
            T result;
            try { result = await action(operation).ConfigureAwait(false); }
            finally
            {
                // Execution has stopped. Keep lease cleanup on this flow in the existing bracket.
                try { operation.Updates.Dispose(); }
                finally { operation.ReleaseMerge(); }
            }
            if (session.Script is not null)
            {
                // Even a read-only statement writes its record. Both changes use this autocommit context.
                await LockWriterAsync(operation.Context, token).ConfigureAwait(false);
                await Catalog.SaveScriptAsync(session.Script, operation.Context, token).ConfigureAwait(false);
            }
            await operation.CompleteAsync().ConfigureAwait(false);
            return result;
        }
        catch (Exception error)
        {
            // An explicit transaction records the error its caller sees as the cause of its abort.
            // If another thread ended the transaction, the session or the database meanwhile, that end is the error.
            var reported = TranslateFailure(operation.FindEnd(error) ?? error);
            try { await operation.AbortAsync(reported).ConfigureAwait(false); }
            // The close of the database ends the transaction itself. It must not replace the statement's outcome.
            catch (ObjectDisposedException) when (IsClosed) { }
            if (ReferenceEquals(reported, error)) { throw; }
            throw reported;
        }
    }

    // Child-root failures cross the engine boundary as the area root's exceptions. A failure the
    // offline storage caused is the database's coded refusal (#1243), checked first: the offline
    // error is a StorageException, which the kernel translation would report as CG06006.
    internal Exception TranslateFailure(Exception error) => TranslateOffline(error) is var offline && !ReferenceEquals(offline, error)
        ? offline
        : TranslateStatementFailure(error);

    private Exception TranslateStatementFailure(Exception error) => TranslateKernelFailure(error) switch
    {
        var translated when !ReferenceEquals(translated, error) => translated,
        _ when error is System.Collections.Generic.KeyNotFoundException => new DatabaseException(ErrorMessages.StatementKeyMissing,
            [new Types.Diagnostic { Code = "CG05031", Message = ErrorMessages.StatementKeyMissing, Severity = Types.DiagnosticSeverity.Error }], error),
        _ when error is InvalidOperationException => new DatabaseException(error.Message, [new Types.Diagnostic
            { Code = "CG03003", Message = error.Message, Severity = Types.DiagnosticSeverity.Error }], error),
        // A label expression or predicate nested deeper than this thread's stack: the walks
        // check the stack before they descend, so the statement fails, not the process.
        _ when error is InsufficientExecutionStackException stack => GraphStatementTooComplex.Create(stack),
        _ => error,
    };

    /// <summary>
    /// Translates a failure of the transaction kernel or the storage child root into the area
    /// root's exception; any other failure is returned unchanged. Statements and the explicit
    /// transaction's commit and rollback share it. An unconfirmed commit leads with
    /// <see cref="OfflineCode"/>, as on every other unconfirmed path (owner decision 24 of
    /// 2026-10-06, #1272).
    /// </summary>
    /// <param name="error">The failure to translate.</param>
    /// <returns>The translated failure, or <paramref name="error"/> itself.</returns>
    internal Exception TranslateKernelFailure(Exception error) => error switch
    {
        _ when DatabaseFailure.TranslateUndoFailure(error) is { } undo => undo,
        _ when DatabaseFailure.Find<TransactionUndoLimitException>(error) is { } limit =>
            new GraphPlanningException("CG05020",
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.UndoLedgerLimit, limit.ChargedBytes), innerException: error),
        DatabaseOfflineException or DatabaseTransactionCommitUnconfirmedException
            or DatabaseTransactionAbortedException or DatabaseTransactionDeadlockException => error,
        DatabaseException { Diagnostics.Count: > 0 } => error,
        GraphUnsupportedPropertyException => new DatabaseException(error.Message, [new Types.Diagnostic
            { Code = GraphUnsupportedPropertyException.Code, Message = error.Message, Severity = Types.DiagnosticSeverity.Error }], error),
        TransactionDeadlockException => DatabaseTransactionDeadlockException.CreateEngineDeadlock(error),
        TransactionAbortedException => DatabaseTransactionAbortedException.CreateEngineAbort("CG04007", error),
        TransactionCommitUnconfirmedException unconfirmed => DatabaseTransactionCommitUnconfirmedException.Create(OfflineCode, Name, unconfirmed),
        // An element whose record or index key outgrows storage fails its statement; the store
        // wrote nothing for it. It derives from StorageException, so it is matched first.
        GraphElementTooLargeException => new DatabaseException(error.Message, [new Types.Diagnostic
            { Code = "CG02009", Message = error.Message, Severity = Types.DiagnosticSeverity.Error }], error),
        _ when DatabaseFailure.IsStorageOperationFailure(error)
            || DatabaseFailure.Find<Assimalign.Cohesion.Database.Indexing.IndexException>(error) is not null
            || DatabaseFailure.Find<GraphCatalogException>(error) is { IsConflict: false, IsCallerError: false }
            => new DatabaseException(error.Message, [new Types.Diagnostic
            { Code = "CG06006", Message = error.Message, Severity = Types.DiagnosticSeverity.Error }], error),
        _ when DatabaseFailure.Find<ObjectDisposedException>(error) is not null
            => new DatabaseException(ErrorMessages.GraphDisposed, [new Types.Diagnostic
            { Code = "CG09019", Message = ErrorMessages.GraphDisposed, Severity = Types.DiagnosticSeverity.Error }], error),
        _ when DatabaseFailure.Find<GraphCatalogException>(error) is { IsConflict: true }
            => new DatabaseTransactionAbortedException(error.Message, [new Types.Diagnostic
            { Code = "CG04007", Message = error.Message, Severity = Types.DiagnosticSeverity.Error }], error),
        _ when DatabaseFailure.Find<GraphCatalogException>(error) is { IsCallerError: true } catalog
            => new DatabaseException(error.Message, catalog.Diagnostics, error),
        _ => error,
    };

    // One database writer at a time is deliberately conservative. The shared
    // lock manager owns waits and releases; readers remain snapshot based.
    internal async ValueTask LockWriterAsync(GraphOperation operation, CancellationToken token)
    {
        await LockWriterAsync(operation.Context, token).ConfigureAwait(false);
        await operation.RefreshWriterSnapshotAsync(token).ConfigureAwait(false);
        operation.WriterLockAcquired();
    }

    internal async ValueTask LockWriterAsync(TransactionContext context, CancellationToken token)
    {
        // An offline database grants no new writer (#1243). A wait for the lock ends with the
        // coded refusal when the database goes offline: the coordinator fails it with the
        // storage's offline error (TransactionCoordinator.AbandonLockWaits), which the caller
        // translates.
        ThrowIfOffline();
        await Coordinator.LockManager.AcquireAsync(context.Sequence, LockResource.Database(), LockMode.Exclusive, token).ConfigureAwait(false);
        try
        {
            // A session may close or its transaction may roll back while this
            // request waits. The end fails the requests it finds queued, but one
            // queued just after it is granted later to the ended owner, which
            // must release that grant before the operation leaves the wait. The
            // kernel sets the state before it releases. While the transaction
            // manager still tracks the owner (a rollback whose undo is deferred),
            // the coordinator's lock manager leaves that release to the manager,
            // which makes it once the undo completes (#1226).
            token.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            ThrowIfOffline();
            if (context.State != TransactionState.Active)
            {
                throw DatabaseException.CreateGraphFailure("CK04002", ErrorMessages.GraphDatabaseLockWriterAsyncDatabase);
            }
        }
        catch
        {
            Coordinator.LockManager.ReleaseAll(context.Sequence);
            throw;
        }
    }

    // Called only under the database writer lock, after all earlier writers
    // finished. Preserve the caller's own uncommitted writes in the latest view.
    // Committed writers may still be tracked after releasing the lock; they
    // must already be visible to the next writer during that handoff.
    internal TransactionSnapshot LatestSnapshot(TransactionContext context) => new(context.Sequence,
        TransactionSequence.None, new TransactionSequence(ulong.MaxValue), Coordinator.GetOpenContexts().Where(item => item.State != TransactionState.Committed).Select(item => item.Sequence));


    /// <inheritdoc />
    /// <remarks>
    /// The coordinator first: it aborts every still-active transaction while the storage is open.
    /// The storage closes even when the coordinator reports a writer whose undo still failed: it
    /// kept that writer in flight in the storage, so the close does not truncate the journal
    /// recovery classifies the writer from (#1226).
    /// </remarks>
    protected override void DisposeCore()
    {
        try
        {
            Coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            DataStorage.Dispose();
        }
    }

    /// <inheritdoc />
    /// <remarks>See <see cref="DisposeCore"/>: the coordinator first, then the storage.</remarks>
    protected override async ValueTask DisposeAsyncCore()
    {
        try
        {
            await Coordinator.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await DataStorage.DisposeAsync().ConfigureAwait(false);
        }
    }
}
