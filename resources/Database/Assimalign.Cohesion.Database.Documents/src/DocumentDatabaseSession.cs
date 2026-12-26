using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Execution.Internal;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents;

/// <summary>
/// A document session: runs OQL statements and its own collection and document operations one at
/// a time, in autocommit or in its explicit transaction.
/// </summary>
/// <remarks>
/// <para>
/// <b>The session's state, its explicit transaction and the "already active" check are the root
/// base's</b> (<see cref="DatabaseSession"/>, §6.4 of the concrete-types plan): BEGIN is refused
/// with "A transaction or operation is already active on this session." while the session's
/// transaction is usable, while another BEGIN runs, or while a statement holds the session; a
/// closed session refuses BEGIN and both execute seams with "The session is closed.", while its
/// collection operations and a collection's document operations run in it check the database
/// first (disposed, then offline) and then report the closed session with the same message; and
/// disposal ends the running statement, then rolls the open transaction back as the session's
/// teardown. This type supplies the model's work: the isolation-level and offline refusals of
/// BEGIN, the statements, and the translation of the kernel's exceptions at the model boundary.
/// </para>
/// <para>
/// <b>A failed statement aborts the explicit transaction (#1225, the contract #1188 set for
/// Graph).</b> The transaction stays the session's transaction until the caller commits, rolls back
/// or disposes it; the session refuses ordinary statements and BEGIN with <c>CD04101</c>.
/// Text ROLLBACK recovers it; text COMMIT reports <c>CD04101</c>, commits nothing and ends it.
/// A failure never turns later statements into autocommit writes. A
/// statement (an OQL statement, a collection operation of the session, or a document operation of
/// a <see cref="DocumentCollection"/> run in the session) holds the session (the base's operation
/// hold) from its start to its end, so a second statement on the session is refused meanwhile, and
/// so is a BEGIN.
/// </para>
/// <para>
/// <b>Option B (concrete-types plan, §6.6).</b> The session exposes the collection operations
/// (<see cref="CreateCollectionAsync"/>, <see cref="GetCollectionAsync"/>,
/// <see cref="DropCollectionAsync"/>, <see cref="GetCollectionsAsync"/>), and
/// <see cref="Database"/> is the unbound <see cref="DocumentDatabase"/>. Every collection and
/// document operation takes the session (owner decision 32 of 2026-10-06): the database has no
/// collection operations of its own, so none runs outside a session or waits for a session's own
/// transaction. Disposing the session closes the session; disposing its database closes the
/// database for every session, and once the close ends the engine forgets it, so the engine's
/// <c>OpenDatabaseAsync</c> opens it again from its files (owner decision 33, #1289); meanwhile
/// the engine's workers skip the closed database, so the engine stays
/// <see cref="EngineState.Running"/>. Before phase 4 the session's database was a session-bound
/// view whose disposal closed the session, so <c>Dispose</c> meant two things on one type.
/// </para>
/// <para>
/// <b>Shape (concrete-types plan, phase 4, #1260).</b> A public sealed leaf of the root's language
/// base, <see cref="DatabaseLanguageSession{TRequest}"/> over <see cref="DocumentQueryRequest"/>,
/// with an internal constructor; <see cref="DocumentDatabase.CreateSessionAsync"/> creates it. The
/// session inherits both execute members: OQL text, and the typed
/// <see cref="DocumentQueryRequest"/>, which is the only request type it takes. The database and
/// the transaction are re-exposed typed with <c>new</c> members over the base's public members.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DocumentDatabaseSession")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.DocumentDatabaseSession.DebugView))]
public sealed class DocumentDatabaseSession : DatabaseLanguageSession<DocumentQueryRequest>
{
    private readonly DocumentDatabase _database;
    private readonly object _sync = new();

    // The statement running on the session, which the session's teardown aborts; statements run
    // one at a time, so there is at most one.
    private DocumentOperation? _operation;

    internal DocumentDatabaseSession(DocumentDatabase database)
        : base(database)
    {
        _database = database;
    }

    /// <summary>
    /// Gets the document database this session is scoped to: the unbound database, whose disposal
    /// closes the database, not the session (option B, §6.6 of the concrete-types plan).
    /// </summary>
    /// <remarks>
    /// Disposing it closes the database for every session of it. Once the close ends the engine
    /// forgets the database, so <see cref="DocumentDatabaseEngine.OpenDatabaseAsync(DatabaseName, CancellationToken)"/>
    /// opens it again from its files as a new instance, with its documents (owner decision 33,
    /// #1289); until then the engine's workers skip it, so the engine stays
    /// <see cref="EngineState.Running"/>. The database has no collection operations of its own
    /// (owner decision 32): they are this session's.
    /// </remarks>
    public new DocumentDatabase Database => _database;

    /// <summary>
    /// Gets the session's explicit transaction until the caller ends it, including an aborted
    /// transaction (<see cref="TransactionState.Faulted"/>) that still waits for the caller's
    /// rollback; null when none is open.
    /// </summary>
    public new DocumentDatabaseTransaction? CurrentTransaction => (DocumentDatabaseTransaction?)base.CurrentTransaction;

    /// <summary>
    /// Begins an explicit transaction at the default isolation level, <see cref="IsolationLevel.Snapshot"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The new transaction, now the session's transaction.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the transaction began.</exception>
    /// <exception cref="ObjectDisposedException">
    /// The database has been disposed (dropped, closed, or its engine disposed) and the session is
    /// still open; a closed session is refused as closed first.
    /// </exception>
    /// <exception cref="DatabaseException">
    /// The session is closed; a transaction or operation is already active on it; or the session's
    /// transaction refuses work (<c>CD04101</c>).
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CD06102</c>, #1243).</exception>
    public new async ValueTask<DocumentDatabaseTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        => (DocumentDatabaseTransaction)await base.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Begins an explicit transaction at the requested isolation level.
    /// </summary>
    /// <param name="isolationLevel">
    /// The isolation level the transaction executes under: <see cref="IsolationLevel.Snapshot"/> or
    /// <see cref="IsolationLevel.ReadCommitted"/>.
    /// </param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The new transaction, now the session's transaction.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the transaction began.</exception>
    /// <exception cref="ObjectDisposedException">
    /// The database has been disposed (dropped, closed, or its engine disposed) and the session is
    /// still open; a closed session is refused as closed first.
    /// </exception>
    /// <exception cref="DatabaseException">
    /// The session is closed; a transaction or operation is already active on it; the session's
    /// transaction refuses work (<c>CD04101</c>); or the document engine does not support
    /// <paramref name="isolationLevel"/>.
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CD06102</c>, #1243).</exception>
    /// <remarks>
    /// The base refuses a closed session and an active transaction or operation before the
    /// isolation level, the disposed database and the offline database are checked.
    /// </remarks>
    public new async ValueTask<DocumentDatabaseTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default)
        => (DocumentDatabaseTransaction)await base.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Creates a new document collection as a statement of this session: in its explicit
    /// transaction when one is open, otherwise in autocommit.
    /// </summary>
    /// <param name="name">The name of the collection to create.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The created collection, bound to this session.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null, empty or white space.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// <paramref name="name"/> names a system collection, or a collection with the same name already
    /// exists; the session is closed, another statement holds it, or its transaction refuses
    /// statements (<c>CD04101</c>).
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CD06102</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionAbortedException">In a transaction at SNAPSHOT: another one created, dropped or changed the collection after its snapshot (retryable).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    public ValueTask<DocumentCollection> CreateCollectionAsync(string name, CancellationToken cancellationToken = default)
        => _database.CreateCollectionAsync(name, this, cancellationToken);

    /// <summary>
    /// Opens an existing document collection as a statement of this session.
    /// </summary>
    /// <param name="name">The name of the collection to open.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The opened collection, bound to this session.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null, empty or white space.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// The collection does not exist in the statement's snapshot; the session is closed, another
    /// statement holds it, or its transaction refuses statements (<c>CD04101</c>).
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CD06102</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    public ValueTask<DocumentCollection> GetCollectionAsync(string name, CancellationToken cancellationToken = default)
        => _database.GetCollectionAsync(name, this, cancellationToken);

    /// <summary>
    /// Drops a document collection, its documents and its indexes as a statement of this session.
    /// </summary>
    /// <param name="name">The name of the collection to drop.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task that completes once the collection is dropped.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null, empty or white space.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseObjectLockedException">The collection is owned by a schema.</exception>
    /// <exception cref="DatabaseException">
    /// <paramref name="name"/> names a system collection, or the collection does not exist; the
    /// session is closed, another statement holds it, or its transaction refuses statements
    /// (<c>CD04101</c>).
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CD06102</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionAbortedException">In a transaction at SNAPSHOT: the collection, its documents or its indexes changed since its snapshot (retryable).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    public ValueTask DropCollectionAsync(string name, CancellationToken cancellationToken = default)
        => _database.DropCollectionAsync(name, this, cancellationToken);

    /// <summary>
    /// Enumerates the collections of the database as one statement of this session, run when the
    /// enumeration starts; the collections are then yielded.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>An async sequence of the collections, bound to this session, in ordinal name order.</returns>
    /// <exception cref="ObjectDisposedException">The database has been disposed (also while the collections are yielded).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// The session is closed (also while the collections are yielded), another statement holds it,
    /// or its transaction refuses statements (<c>CD04101</c>).
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CD06102</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    public IAsyncEnumerable<DocumentCollection> GetCollectionsAsync(CancellationToken cancellationToken = default)
        => _database.GetCollectionsAsync(this, cancellationToken);

    /// <summary>
    /// Parses and executes one statement. Transaction control is dispatched before ordinary
    /// statement admission, so ROLLBACK can recover an aborted transaction. Malformed text in an
    /// aborted transaction retains CD04101; a parse failure otherwise aborts the transaction.
    /// </summary>
    /// <param name="parse">Parses the statement text into its request.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The statement's result.</returns>
    internal async ValueTask<DatabaseResult> ExecuteStatementAsync(Func<DocumentQueryRequest> parse, CancellationToken cancellationToken)
    {
        ThrowIfNotOpen();
        _database.ThrowIfOffline();
        DocumentQueryRequest request;
        try
        {
            request = parse();
        }
        catch (DatabaseException error)
        {
            ThrowIfTransactionRefuses();
            await AbortTransactionAsync(error).ConfigureAwait(false);
            throw;
        }

        return await ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Holds the session for one statement and admits it into the explicit transaction, if one is
    /// open: the statement's start. The statement releases both through
    /// <see cref="ReleaseOperation"/>.
    /// </summary>
    /// <returns>The explicit transaction the statement runs in, or null for autocommit.</returns>
    /// <exception cref="DatabaseException">
    /// The session is closed; another statement or a BEGIN holds it; or its transaction refuses
    /// statements (<c>CD04101</c>).
    /// </exception>
    internal DocumentDatabaseTransaction? EnterOperation()
    {
        if (!TryEnterOperation())
        {
            throw DatabaseException.CreateDocumentsFailure("CK07003", ErrorMessages.DatabaseSessionEnterOperationDatabase);
        }

        var transaction = CurrentTransaction;
        if (transaction is null || transaction.TryBeginStatement())
        {
            return transaction;
        }

        ExitOperation();
        throw transaction.CreateStatementRefusal();
    }

    /// <summary>
    /// Records the statement that holds the session, so the session's teardown aborts it.
    /// </summary>
    /// <param name="operation">The statement's operation.</param>
    /// <exception cref="DatabaseException">The session closed while the statement started.</exception>
    internal void Track(DocumentOperation operation)
    {
        // The check and the write share the lock the teardown reads under, after it marked the
        // session closed: either the teardown sees the operation, or the operation sees the close.
        lock (_sync)
        {
            ThrowIfClosed();
            _operation = operation;
        }
    }

    /// <summary>
    /// Ends a statement <see cref="EnterOperation"/> started: its admission into the transaction, if
    /// any, and its hold on the session.
    /// </summary>
    /// <param name="transaction">The explicit transaction the statement ran in, or null.</param>
    internal void ReleaseOperation(DocumentDatabaseTransaction? transaction)
    {
        transaction?.EndStatement();
        lock (_sync)
        {
            _operation = null;
        }

        ExitOperation();
    }

    /// <summary>
    /// Throws once the database has been disposed or the session is closed ("The session is
    /// closed.").
    /// </summary>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="DatabaseException">The session is closed.</exception>
    internal void ThrowIfNotOpen()
    {
        _database.EnsureNotDisposed();
        ThrowIfClosed();
    }

    /// <summary>Checks command admission before semantic validation or response preflight.</summary>
    internal void ThrowIfCommandRefuses()
    {
        ThrowIfNotOpen();
        _database.ThrowIfOffline();
        ThrowIfTransactionRefuses();
    }

    /// <summary>
    /// Aborts the explicit transaction for a statement that failed outside an engine operation
    /// (parsing, command preflight or wire serialization). A statement running concurrently on
    /// the session (a caller contract violation)
    /// owns the session; its own outcome decides the transaction's.
    /// </summary>
    /// <param name="cause">The failure the caller observes.</param>
    /// <returns>A task that completes once the transaction is aborted, or at once.</returns>
    internal async ValueTask AbortTransactionAsync(Exception cause)
    {
        if (CurrentTransaction is not { } transaction ||
            (!transaction.AcceptsStatements && !Assimalign.Cohesion.Database.Internal.DatabaseFailure.IsCorruption(cause)))
        {
            return;
        }

        bool held;
        try
        {
            held = TryEnterOperation();
        }
        catch (DatabaseException) when (State == SessionState.Closed)
        {
            // The session closed meanwhile: its teardown ends the transaction.
            return;
        }

        if (!held)
        {
            return;
        }

        try
        {
            await transaction.AbortForFailedStatementAsync(cause).ConfigureAwait(false);
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <inheritdoc />
    protected override async ValueTask<DatabaseTransaction> BeginTransactionCoreAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
    {
        if (isolationLevel is not (IsolationLevel.Snapshot or IsolationLevel.ReadCommitted))
        {
            throw DatabaseException.CreateDocumentsFailure("CK04001", ErrorMessages.BeginTransactionCoreAsyncDatabase);
        }

        _database.EnsureNotDisposed();
        _database.ThrowIfOffline();
        var transactionStart = (_database.Engine.EngineOptions.TimeProvider ?? TimeProvider.System).GetUtcNow();
        TransactionContext context;
        try
        {
            context = await _database.BeginContextAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Begin uses the same child-root translation as operations, including I/O and offline refusals.
            var reported = _database.TranslateFailure(error);
            if (ReferenceEquals(reported, error))
            {
                throw;
            }

            throw reported;
        }

        return new DocumentDatabaseTransaction(_database.Coordinator, context, _database, transactionStart);
    }

    /// <inheritdoc />
    protected override ValueTask<DatabaseResult> ExecuteCoreAsync(DocumentQueryRequest request, CancellationToken cancellationToken)
    {
        _database.EnsureNotDisposed();
        _database.ThrowIfOffline();
        if (request.Statement.OqlExpression is not OqlTransactionExpression { Command: OqlTransactionCommand.Rollback or OqlTransactionCommand.RollbackToSavepoint }
            || request.Statement.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        { ThrowIfPartialUndoPending(); }
        if (request.Statement.OqlExpression is OqlTransactionExpression transaction &&
            !request.Statement.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            if (request.Parameters is not null)
            {
                foreach (var pair in request.Parameters) { DocumentExpressionEvaluator.RefuseVectorParameter(pair.Value); }
            }
            return ExecuteTransactionControlAsync(transaction, cancellationToken);
        }
        return _database.RunAsync(this, operation =>
        {
            LastQueryDocumentsRead = 0;
            LastQueryDocumentsParsed = 0;
            LastQueryKeyLookups = 0;
            LastQuerySubqueriesExecuted = 0;
            LastQueryIndexEntriesRead = 0;
            // Preserve the typed seam's parse diagnostics before touching an error-recovery AST.
            foreach (var diagnostic in request.Statement.Diagnostics)
            {
                if (diagnostic.Severity == DiagnosticSeverity.Error)
                {
                    return DocumentPlanExecutor.ExecuteAsync(_database, operation, request.Statement, request.Parameters, cancellationToken);
                }
            }
            if (request.Statement.OqlExpression is
                (OqlCreateCollectionExpression or OqlDropCollectionExpression or OqlCreateIndexExpression or OqlDropIndexExpression) &&
                CurrentTransaction is not null)
            {
                throw new DocumentPlanningException("CD04105", ErrorMessages.TransactionDdlInvalid, request.Statement.OqlExpression.Location);
            }
            var parameters = ParameterBindings.Normalize(request.Parameters, name =>
                new DocumentPlanningException("CD01009", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SessionExecuteCoreAsyncFailure, name)),
                DocumentExpressionEvaluator.RefuseVectorParameter);
            if (request.Statement.OqlExpression is OqlExplainExpression explain)
            {
                operation.EnsureActive();
                cancellationToken.ThrowIfCancellationRequested();
                new DocumentExpressionEvaluator(null, parameters, cancellationToken, operation: operation).ValidateInputs(explain.Statement);
                var plan = new DocumentPlanner(_database.Catalog, operation.Context.Snapshot, parameters, cancellationToken,
                    estimateSinglePath: true, functions: _database.Engine.Functions, inLists: operation.InLists).Plan((OqlExpression)explain.Statement, explain.Text, operation);
                return ValueTask.FromResult<DatabaseResult>(DocumentPlanner.Describe(plan, request.Statement.Diagnostics));
            }
            new DocumentExpressionEvaluator(null, parameters, cancellationToken, operation: operation).ValidateInputs(request.Statement.OqlExpression);
            return DocumentPlanExecutor.ExecuteAsync(_database, operation, request.Statement, parameters, cancellationToken, request.Shared);
        }, cancellationToken);
    }

    /// <summary>JSON documents read by the last admitted OQL statement, before its residual filter.</summary>
    internal long LastQueryDocumentsRead { get; set; }

    // How often the last OQL statement parsed stored content, or content it wrote and returns.
    internal long LastQueryDocumentsParsed { get; set; }
    internal long LastQueryKeyLookups { get; set; }

    internal long LastQuerySubqueriesExecuted { get; set; }
    // Snapshot-visible entries advanced by the ordered catalog cursor, including
    // stale references and the next bucket's boundary lookahead; excludes read-ahead.
    internal long LastQueryIndexEntriesRead { get; set; }

    // Dispatch before allocating an async frame, preserving ordinary control field counts.
    private ValueTask<DatabaseResult> ExecuteTransactionControlAsync(OqlTransactionExpression expression, CancellationToken cancellationToken)
    {
        ThrowIfNotOpen();
        cancellationToken.ThrowIfCancellationRequested();
        return expression.SavepointName is { } name
            ? ExecuteSavepointControlAsync(expression, name, cancellationToken)
            : ExecuteWholeTransactionControlAsync(expression, cancellationToken);
    }

    private async ValueTask<DatabaseResult> ExecuteSavepointControlAsync(OqlTransactionExpression expression, string name, CancellationToken cancellationToken)
    {
        try
        {
            if (expression.Command == OqlTransactionCommand.Savepoint) { await CreateSavepointAsync(name, cancellationToken).ConfigureAwait(false); }
            else if (expression.Command == OqlTransactionCommand.ReleaseSavepoint) { await ReleaseSavepointAsync(name, cancellationToken).ConfigureAwait(false); }
            else { await RollbackToSavepointAsync(name, cancellationToken).ConfigureAwait(false); }
        }
        catch (Exception error)
        {
            var reported = Assimalign.Cohesion.Database.Internal.DatabaseFailure.TranslateSavepointFailure(
                _database.TranslateFailure(error), CurrentTransaction?.Context);
            // The fence is recoverable; corruption still aborts the writer (#1364).
            await AbortTransactionAsync(reported).ConfigureAwait(false);
            if (ReferenceEquals(reported, error)) { throw; }
            throw reported;
        }
        return DocumentCommandResult.Success;
    }

    private async ValueTask<DatabaseResult> ExecuteWholeTransactionControlAsync(OqlTransactionExpression expression, CancellationToken cancellationToken)
    {
        if (expression.Command == OqlTransactionCommand.Begin)
        {
            try
            {
                await BeginTransactionAsync(expression.Isolation == OqlTransactionIsolation.ReadCommitted
                    ? IsolationLevel.ReadCommitted : IsolationLevel.Snapshot, cancellationToken).ConfigureAwait(false);
            }
            catch (DatabaseException error) when (error.Diagnostics.Any(diagnostic => diagnostic.Code == "CK04004"))
            {
                // Only a nested BEGIN aborts existing work. An overlapping BEGIN can fail
                // with CK07003 before another BEGIN publishes its successful transaction.
                await AbortTransactionAsync(error).ConfigureAwait(false);
                throw;
            }
        }
        else
        {
            var transaction = CurrentTransaction ??
                throw new DocumentPlanningException("CD04104", ErrorMessages.TransactionNotOpen, expression.Location);
            if (expression.Command == OqlTransactionCommand.Commit)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        return DocumentCommandResult.Success;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The document session's text seam: the text becomes the request that the typed member takes. It
    /// is parsed as OQL (<see cref="DocumentQueryRequest.FromOql"/>), unless the database kept the
    /// statement of an earlier execution. A statement that fails to parse aborts an explicit
    /// transaction as an execution failure does.
    /// </remarks>
    protected override ValueTask<DatabaseResult> ExecuteCoreAsync(string statement, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
        => ExecuteStatementAsync(() => DocumentQueryRequest.Read(_database, statement, parameters), cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Aborts the statement running on the session, if any, with "The document session closed
    /// while the operation was running."; the base then ends the open transaction. An aborted
    /// statement of an explicit transaction records that cause first, so a later commit reports it.
    /// </remarks>
    protected override async ValueTask DisposeAsyncCore()
    {
        DocumentOperation? operation;
        lock (_sync)
        {
            operation = _operation;
        }

        if (operation is not null)
        {
            await operation.AbortAsync(DatabaseException.CreateEngineFailure("CK07004", ErrorMessages.SessionDisposeAsyncCoreDatabase)).ConfigureAwait(false);
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Documents.DocumentDatabaseSession _target;

        public DebugView(global::Assimalign.Cohesion.Database.Documents.DocumentDatabaseSession value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Documents.DocumentDatabase Database => _target.Database;
    }
}
