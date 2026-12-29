using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// A SQL database session, bound to the database's MVCC transaction manager: explicit and
/// auto-commit statements alike run under a <see cref="TransactionContext"/> paired with a storage
/// bracket, so visibility semantics never fork between the two paths.
/// </summary>
/// <remarks>
/// <para>
/// <b>The session's state, its explicit transaction and the "already active" check are the root
/// base's</b> (<see cref="DatabaseSession"/>, §6.4 of the concrete-types plan): a typed BEGIN is
/// refused with "A transaction or operation is already active on this session." while the
/// session's transaction is usable, a closed session refuses everything with "The session is
/// closed.", and disposal ends the open transaction as the session's teardown (a later commit of it
/// reports <c>CS04005</c> naming the closure). This type supplies the model's work: the
/// isolation-level and offline refusals of BEGIN, the statements, the SQL transaction-control
/// statements (<c>BEGIN</c>, <c>SET TRANSACTION</c>, <c>COMMIT</c>, <c>ROLLBACK</c>) and the translation of the kernel's
/// exceptions at the model boundary.
/// </para>
/// <para>
/// <b>A statement is statement-atomic.</b> Inside an explicit transaction, a statement that fails
/// writes nothing and leaves the transaction active (the owner's 2026-10-04 per-statement decision).
/// Wire result encoding is part of statement execution (#1651). A statement is admitted
/// into the transaction through the base's operation admission, so a commit cannot start while it
/// runs, and a transaction that refuses work (its commit or rollback is running, or the kernel
/// ended it under its caller) refuses the statement. Statements and COPY share the base's
/// operation hold; BEGIN and SAVEPOINT controls take that hold internally.
/// </para>
/// <para>
/// <b>Transaction control through statement text.</b> <c>BEGIN</c> on a session with a usable
/// transaction and <c>COMMIT</c> or <c>ROLLBACK</c> without one are state misuse, reported as
/// diagnostics (<c>CS04001</c>, <c>CS04002</c>) without throwing or changing the transaction.
/// <c>BEGIN</c> on a session whose transaction refuses work throws that transaction's refusal, as
/// the typed BEGIN does; <c>COMMIT</c> and <c>ROLLBACK</c> end the transaction through the base, so
/// a <c>COMMIT</c> of a transaction the kernel ended rolls it back and throws <c>CS04005</c>.
/// </para>
/// <para>
/// A changed definition during a lock wait causes the engine to replan the statement.
/// If the transaction's snapshot still requires a replaced table, execution throws
/// <see cref="DatabaseTransactionAbortedException"/> with <c>CS04006</c>. The transaction
/// remains usable. Run that statement in a new transaction.
/// </para>
/// <para>
/// <b>Shape (concrete-types plan, phase 4, #1260).</b> A public sealed leaf of the root's language
/// base, <see cref="DatabaseLanguageSession{TRequest}"/> over <see cref="SqlQueryRequest"/>, with an
/// internal constructor; <see cref="SqlDatabase.CreateSessionAsync"/> creates it. The session
/// inherits both execute members: SQL text, and the typed <see cref="SqlQueryRequest"/>, which is
/// the only request type it takes. The database and the transaction are re-exposed typed with
/// <c>new</c> members over the base's public members.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlDatabaseSession")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.SqlDatabaseSession.DebugView))]
public sealed partial class SqlDatabaseSession : DatabaseLanguageSession<SqlQueryRequest>
{
    private SqlSequenceSessionState? _sequenceState;
    private SqlUserChange? _userChange;
    // Only a server session supplies a role check. Embedded code owns the database.
    internal Action<DatabaseRole>? RequireRole { get; set; }

    internal SqlSequenceSessionState SequenceState => _sequenceState ??= new SqlSequenceSessionState();

    internal bool HasRetainedState => _sequenceState is { Values.Count: > 0 } ||
        _resetValuesCaptured && (_statementTimeout != _initialStatementTimeout || _lockTimeout != _initialLockTimeout);

    private readonly SqlDatabase _database;
    private readonly TransactionCoordinator _coordinator;
    private readonly SqlQueryExecutor _executor;
    private readonly SqlQueryParserOptions _parserOptions;
    private readonly string? _provisioningSchema;
    private readonly TransactionSequence? _ddlLockOwner;

    // BEGIN without options and every auto-commit statement use Snapshot. SET TRANSACTION
    // configures only the current block, never the session or a pooled connection's default.
    private readonly IsolationLevel _isolationLevel = IsolationLevel.Snapshot;
    private SqlStatementMetrics? _lastStatementMetrics;
    private (ulong Definition, ulong Storage)? _failedGeneration;
    private bool _failedDuringPublication;
    private TimeSpan? _statementTimeout;
    private CancellationTokenSource? _statementTimer;
    private CancellationToken _statementCallerToken;
    private TimeSpan? _lockTimeout;
    private bool _resetValuesCaptured;
    private TimeSpan? _initialStatementTimeout;
    private TimeSpan? _initialLockTimeout;

    /// <summary>Opens a session over a database.</summary>
    /// <param name="database">The database.</param>
    /// <param name="coordinator">The database's transaction coordinator.</param>
    /// <param name="executor">The statement executor.</param>
    /// <param name="parserOptions">
    /// The engine's parser options: statement text parses with its expression nesting limit, and
    /// a typed request nested deeper is refused (#1151).
    /// </param>
    /// <param name="provisioningSchema">The database ownership identifier for a declared script, if any.</param>
    /// <param name="ddlLockOwner">The test-only retained DDL lock owner for statement baselines and adjacent-FK lock probes.</param>
    internal SqlDatabaseSession(
        SqlDatabase database,
        TransactionCoordinator coordinator,
        SqlQueryExecutor executor,
        SqlQueryParserOptions parserOptions,
        string? provisioningSchema = null,
        TransactionSequence? ddlLockOwner = null)
        : base(database)
    {
        _database = database;
        _coordinator = coordinator;
        _executor = executor;
        _parserOptions = parserOptions;
        _provisioningSchema = provisioningSchema;
        _ddlLockOwner = ddlLockOwner;
    }

    /// <summary>
    /// Gets the SQL database this session is scoped to.
    /// </summary>
    public new SqlDatabase Database => _database;

    /// <summary>
    /// Gets the session's explicit transaction until the caller ends it, including one the kernel
    /// ended under its caller (<see cref="TransactionState.Faulted"/>), which waits for the caller's
    /// rollback; null when none is open. A failed statement never ends it.
    /// </summary>
    public new SqlDatabaseTransaction? CurrentTransaction => (SqlDatabaseTransaction?)base.CurrentTransaction;

    /// <summary>
    /// Gets the previous statement's execution observability (access path,
    /// records examined) — the behavioral proof surface access-path tests read.
    /// </summary>
    internal SqlStatementMetrics? LastStatementMetrics => _lastStatementMetrics;

    /// <summary>Reads covered candidates through their heap references for differential tests.</summary>
    internal bool ForceHeapForCoveredReads { get; set; }

    /// <summary>
    /// Gets or sets this session's statement execution timeout override. Null inherits the engine
    /// option; zero disables it. Changes apply to subsequent statements. A started commit always
    /// completes. Like execution, setting this property requires single-threaded session use.
    /// DISCARD ALL restores the value configured before the session's first statement.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative or exceeds int.MaxValue milliseconds.</exception>
    public TimeSpan? StatementTimeout
    {
        get => _statementTimeout;
        set
        {
            if (value is { } timeout) { SqlTimeoutSettings.Validate(timeout, nameof(value)); }
            _statementTimeout = value;
        }
    }

    /// <summary>
    /// Gets or sets this session's timeout override for each individual lock wait, including
    /// unique-index waits. Null inherits the engine option; zero disables it. Changes apply to
    /// subsequent statements and require single-threaded session use.
    /// DISCARD ALL restores the value configured before the session's first statement.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative or exceeds int.MaxValue milliseconds.</exception>
    public TimeSpan? LockTimeout
    {
        get => _lockTimeout;
        set
        {
            if (value is { } timeout) { SqlTimeoutSettings.Validate(timeout, nameof(value)); }
            _lockTimeout = value;
        }
    }

    internal Action<long, long?>? ProvisioningProgress { get; set; }

    // Set only by the owning wire pump; embedded execution needs no wire buffers.
    internal SqlResultPreparation? ResultPreparation { get; set; }

    // Test-only observation of the real timer token, so commit-boundary proofs await its expiry.
    internal Action<CancellationToken>? StatementTimerArmed { get; set; }

    // Move the real timer's deadline to a deterministic apply/publication boundary in tests.
    internal void ExpireStatementTimerForTest() => _statementTimer!.CancelAfter(TimeSpan.FromMilliseconds(1));

    /// <summary>
    /// Begins an explicit transaction at the default isolation level, <see cref="IsolationLevel.Snapshot"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The new transaction, now the session's transaction.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the transaction began.</exception>
    /// <exception cref="ObjectDisposedException">The session's database has been disposed.</exception>
    /// <exception cref="DatabaseException">
    /// The session is closed; a transaction or operation is already active on it; or the session's
    /// transaction refuses work (<c>CS04005</c>).
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CS04004</c>, #1243).</exception>
    public new async ValueTask<SqlDatabaseTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        => (SqlDatabaseTransaction)await base.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Begins an explicit transaction at the requested isolation level.
    /// </summary>
    /// <param name="isolationLevel">The isolation level the transaction executes under.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The new transaction, now the session's transaction.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the transaction began.</exception>
    /// <exception cref="ObjectDisposedException">The session's database has been disposed.</exception>
    /// <exception cref="DatabaseException">
    /// The session is closed; a transaction or operation is already active on it; the session's
    /// transaction refuses work (<c>CS04005</c>); or <paramref name="isolationLevel"/> is
    /// <see cref="IsolationLevel.Serializable"/>.
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CS04004</c>, #1243).</exception>
    /// <remarks>
    /// The session begins an MVCC transaction context on the database's transaction manager
    /// alongside the physical storage bracket (paired under one sequence):
    /// <see cref="IsolationLevel.Snapshot"/> fixes the visibility snapshot (and the catalog capture
    /// system views read) at begin, <see cref="IsolationLevel.ReadCommitted"/> refreshes both per
    /// statement. <see cref="IsolationLevel.Serializable"/> is rejected: the engine has no
    /// serialization-conflict detection yet, and the root contract forbids running a transaction
    /// weaker than requested. The base refuses a closed session and an active transaction, and
    /// observes the token, before the isolation level and the offline database are checked.
    /// </remarks>
    public new async ValueTask<SqlDatabaseTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default)
        => (SqlDatabaseTransaction)await base.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override async ValueTask<DatabaseTransaction> BeginTransactionCoreAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
    {
        _database.ThrowIfOffline();
        if (isolationLevel == IsolationLevel.Serializable)
        {
            throw DatabaseException.CreateEngineFailure("CK04001",
                ErrorMessages.BeginTransactionCoreAsyncDatabase);
        }

        var transactionStart = (_database.Engine.EngineOptions.TimeProvider ?? TimeProvider.System).GetUtcNow();
        TransactionContext? context = null;
        TransactionContext? configurationPin = null;
        try
        {
            // The pin only retains versions; it captures no catalog bindings. A TRUNCATE
            // marker may publish after it: the context and catalog below are still captured
            // together on the publication's later side, and see its replacement owner.
            configurationPin = await _coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false);
            await _database.Catalog.TruncateSnapshotGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                context = await _coordinator.BeginAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
                return new SqlDatabaseTransaction(_coordinator, context, _database,
                    _executor.CaptureCatalogSnapshot(), transactionStart, configurationPin);
            }
            finally { _database.Catalog.TruncateSnapshotGate.Release(); }
        }
        catch (Exception exception)
        {
            // Offline storage leaves recovery to abort these contexts. Cleanup preserves
            // the original construction, catalog capture or canceled gate-wait failure.
            if (!_database.IsOffline)
            {
                try { if (context is not null) { await _coordinator.RollbackAsync(context, CancellationToken.None).ConfigureAwait(false); } }
                catch (Exception) { /* Preserve the original capture/construction failure. */ }
                try { if (configurationPin is not null) { await _coordinator.RollbackAsync(configurationPin, CancellationToken.None).ConfigureAwait(false); } }
                catch (Exception) { /* Preserve the original capture/construction failure. */ }
            }
            if (context is null)
            {
                var translated = _database.TranslateFailure(exception);
                if (!ReferenceEquals(translated, exception)) { throw translated; }
            }
            throw;
        }
    }

    /// <inheritdoc />
    protected override ValueTask<DatabaseResult> ExecuteCoreAsync(SqlQueryRequest request, CancellationToken cancellationToken)
        => ExecuteRequestAsync(request, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// The SQL session's text seam: the statement is parsed with the SQL dialect, under the
    /// engine's expression nesting limit, into the <see cref="SqlQueryRequest"/> the typed member
    /// takes. The SQL wire server executes the statement text it receives through this member of
    /// its typed session. A parse that runs out of stack fails with <c>CS05004</c>, as any other
    /// walk over the statement does.
    /// </remarks>
    protected override ValueTask<DatabaseResult> ExecuteCoreAsync(string statement, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
    {
        try { return ExecuteRequestAsync(SqlQueryRequest.FromSql(statement, parameters, _parserOptions, _database.Name), cancellationToken); }
        catch (DatabaseException)
        {
            if (_database.IsClosed) { ThrowIfFencedDatabaseDisposed(); }
            _database.ThrowIfOffline();
            ThrowIfPartialUndoPending();
            throw;
        }
    }

    /// <summary>Executes one request with a receipt that cannot attach to any later session request.</summary>
    internal ValueTask<DatabaseResult> ExecuteScriptAsync(SqlQueryRequest request, SqlCatalogScriptPublication receipt, CancellationToken cancellationToken)
        => ExecuteRequestAsync(request, cancellationToken, receipt);

    private ValueTask<DatabaseResult> ExecuteRequestAsync(SqlQueryRequest request, CancellationToken cancellationToken, SqlCatalogScriptPublication? scriptReceipt = null)
    {
        if (_database.IsClosed) { ThrowIfFencedDatabaseDisposed(); }
        if (request.Statement.FirstError is null)
        {
            RequireRole?.Invoke(SqlStatementRole.Of(request.Statement.SqlExpression));
        }
        // Refuse before a competing request can replace the active export's timer state.
        // The export's own internal request still uses the ordinary execution pipeline.
        if (Volatile.Read(ref _copyOperation) is { } copy && !ReferenceEquals(copy.Request, request))
        { throw new InvalidOperationException(ErrorMessages.CopyAlreadyActive); }
        if (!_resetValuesCaptured)
        {
            _initialStatementTimeout = _statementTimeout;
            _initialLockTimeout = _lockTimeout;
            _resetValuesCaptured = true;
        }
        var statementTimeout = StatementTimeout ?? _database.Engine.EngineOptions.StatementTimeout;
        var lockTimeout = LockTimeout ?? _database.Engine.EngineOptions.LockTimeout;
        return IsTransactionControl(request) || (statementTimeout == TimeSpan.Zero && lockTimeout == TimeSpan.Zero)
            ? ExecuteUntimedRequestAsync(request, cancellationToken, scriptReceipt)
            : ExecuteTimedRequestAsync(request, statementTimeout, lockTimeout, cancellationToken, scriptReceipt);
    }

    private void ThrowIfFencedDatabaseDisposed()
    {
        // Preserve the existing CS04005 outcome for a transaction the kernel already ended.
        // During the earlier disposed-admission window, a live retry fence cannot hide disposal.
        if (CurrentTransaction is { } transaction && TransactionCoordinator.IsPartialUndoPending(transaction.Context))
        { throw transaction.CreateStatementRefusal(); }
    }

    private async ValueTask<DatabaseResult> ExecuteTimedRequestAsync(SqlQueryRequest request, TimeSpan statementTimeout,
        TimeSpan lockTimeout, CancellationToken cancellationToken, SqlCatalogScriptPublication? scriptReceipt)
    {
        using var timer = statementTimeout == TimeSpan.Zero ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer?.CancelAfter(statementTimeout);
        using var lockScope = lockTimeout == TimeSpan.Zero ? null : _coordinator.LockManager.EnterLockTimeout(lockTimeout);
        try
        {
            _statementTimer = timer;
            _statementCallerToken = cancellationToken;
            if (timer is not null) { StatementTimerArmed?.Invoke(timer.Token); }
            // Only execution receives the linked token. Auto-commit and self-committing DDL
            // retain #1246's uncancellable commit/cleanup boundary and deliver their result.
            return await ExecuteUntimedRequestAsync(request, timer?.Token ?? cancellationToken, scriptReceipt).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && timer?.IsCancellationRequested == true)
        {
            throw SqlTimeoutException.Statement(exception, request.Statement.SqlExpression.Location);
        }
        catch (TransactionLockTimeoutException exception)
        {
            throw SqlTimeoutException.Lock(exception, request.Statement.SqlExpression.Location);
        }
        finally { _statementTimer = null; _statementCallerToken = default; }
    }

    private IDisposable? EnterDdlStatement(SqlQueryRequest request)
        => _provisioningSchema is null && IsSelfCommitting(request)
            ? _database.DdlInterlock.EnterStatement(_database.Name.ToString()) : null;

    private async ValueTask<DatabaseResult> ExecuteAfterAdmissionAsync(ValueTask admission, SqlQueryRequest request,
        CancellationToken cancellationToken, SqlCatalogScriptPublication? scriptReceipt)
    {
        await admission.ConfigureAwait(false);
        using var ddl = EnterDdlStatement(request);
        return await ExecuteStatementAsync(request, cancellationToken, scriptReceipt).ConfigureAwait(false);
    }

    private async ValueTask<DatabaseResult> ExecuteUntimedRequestAsync(SqlQueryRequest request, CancellationToken cancellationToken, SqlCatalogScriptPublication? scriptReceipt)
    {
        _database.ThrowIfOffline();
        // The statement's own metrics are the ones set after this point; a statement that fails
        // before it runs leaves the previous statement's, which never classify this one.
        var previousMetrics = _lastStatementMetrics;
        long readerEpoch = EnterStatementExecution(request);
        _failedGeneration = null;
        try
        {
            if (IsSelfCommitting(request) && CurrentTransaction is null)
            {
                // Derive a verifier before acquiring any DDL lease, definition lock or storage
                // admission. Only this execution owns it, even for a reusable typed request.
                if (request.Statement.FirstError is null &&
                    request.Statement.SqlExpression is SqlCreateUserExpression or SqlAlterUserExpression or SqlDropUserExpression)
                {
                    _userChange = SqlUserChange.Bind(request);
                }
                // Wait before taking any DDL lease or object grant. Keep the
                // pause awaiter out of the state saved by every suspended query.
                var admission = _database.Catalog.WaitForAdmissionAsync(cancellationToken);
                if (!admission.IsCompletedSuccessfully)
                {
                    return await ExecuteAfterAdmissionAsync(admission, request, cancellationToken, scriptReceipt).ConfigureAwait(false);
                }
                admission.GetAwaiter().GetResult();
            }
            using var ddl = EnterDdlStatement(request);
            while (true)
            {
                try { return await ExecuteStatementAsync(request, cancellationToken, scriptReceipt).ConfigureAwait(false); }
                catch (SqlDefinitionChangedException) when ((!IsSelfCommitting(request) || CurrentTransaction is not null)
                    && CanRebind(request, previousMetrics))
                {
                    PrepareRetry(cancellationToken);
                }
                // The statement lost a row and has waited for it.
                catch when (_beginAgain && !IsTransactionControl(request)) { PrepareTry(); }
            }
        }
        catch (Exception exception) when (_database.TranslateFailure(exception, selfCommitted: SelfCommitted(request, previousMetrics)) is var translated
            && !ReferenceEquals(translated, exception))
        {
            // A statement that met the offline storage (#1243) gets the coded refusal, unless its
            // work may survive the reopen: a self-committing DDL statement that already committed a
            // catalog change a reopened database shows, or a bracket whose commit record was
            // written, is unconfirmed instead (#1272). The unconfirmed commit that took the database offline
            // keeps its own type. Both lead with CS04004.
            throw translated;
        }
        catch (Exception exception) when (exception is DatabaseException or InsufficientExecutionStackException
            or DatabaseTypeException or InvalidOperationException { InnerException: DatabaseTypeException })
        {
            // Share the existing catch slot: an additional catch variable grows the Debug
            // async state machine and allocates another eight bytes on every statement.
            if (exception is not (InsufficientExecutionStackException or SqlEvaluationException { Code: SqlEvaluationException.StatementTooComplexCode }))
            {
                ThrowLocatedFailure(exception, request.Statement.SqlExpression);
                throw;
            }
            SqlDatabaseEventSource.Log.StatementTooComplex(_database.Name, -1);
            // Every recursive walk over a statement (the system-relation scan, planning,
            // evaluation, CHECK validation) checks the stack before it descends (#1151). The
            // nesting limit bounds how deep a statement nests, not how much stack the walks need
            // on the thread that runs them, so a statement within a high configured limit, or a
            // statement run on a thread too small for it gets here, including a stored CHECK or
            // DEFAULT the statement reads back on first use. It is PostgreSQL's backstop
            // (SQLSTATE 54001): the statement fails as this statement's error, the auto-commit
            // context has rolled back, an explicit transaction stays active, and the session
            // stays usable.
            if (exception is InsufficientExecutionStackException)
            {
                throw SqlEvaluationException.StatementTooComplex((InsufficientExecutionStackException)exception).At(request.Statement.SqlExpression.Location);
            }
            ThrowLocatedFailure((DatabaseException)exception, request.Statement.SqlExpression);
            throw;
        }
        finally
        {
            try
            {
                if (request.Statement.SqlExpression is SqlDropTableExpression or SqlDropSchemaExpression or SqlTruncateExpression or SqlCreateTableAsExpression or SqlAlterTableExpression or SqlDropIndexExpression or SqlCreateIndexExpression)
                {
                    _database.TableReclamation.Request();
                }
                TraceStatementCompletion(request, previousMetrics);
            }
            finally
            {
                if (!IsTransactionControl(request)) { _userChange = null; }
                ReleaseStatementResources(_lastStatementMetrics);
                try { _database.TableReclamation.ExitStatement(readerEpoch); }
                finally { ExitExecution(request); }
            }
        }
    }

    // Keep the metrics reference off the Debug async state machine.
    private static void ReleaseStatementResources(SqlStatementMetrics? completed)
    {
        if (completed is null) { return; }
        // The session retains metrics after execution, but wire buffers belong to delivery.
        completed.ResultPreparation = null;
        // EXPLAIN and failures during planning can admit a pattern without entering an execution scope.
        SqlJsonPathExecution.RegexCacheFor(completed)?.Dispose();
    }

    // Kept outside the async state machine: locating failures adds no successful-statement fields
    // or allocations. Preserve concrete exception contracts and any more specific expression span.
    private static void ThrowLocatedFailure(Exception original, SqlQueryExpression expression)
    {
        // The runtime wraps a throwing sort comparer in InvalidOperationException.
        // Preserve the type system's original failure in either case.
        var failure = original as DatabaseException ?? new SqlExecutionException(SqlExecutionException.InternalErrorCode,
            ErrorMessages.StatementTypeFailure, original is DatabaseTypeException ? original : original.InnerException);
        var location = expression.Location;
        if (expression.Text is { } text)
        {
            if (location is not null && (location.Start < 0 || location.End < location.Start || location.End > text.Length))
            { location = Location.Create(1, 1 + text.Count(character => character == '\n'), 0, text.Length); }
            if (failure.Diagnostics.Exists(diagnostic =>
                diagnostic.Start is { } start && (start < 0 || start > text.Length || diagnostic.End is not { } end || end < start || end > text.Length)
                || diagnostic.Start is null && diagnostic.End is not null))
            {
                // Persisted boundaries discard their own locations. This final bound also refuses
                // malformed locations supplied by application code, without clipping a foreign span.
                failure = SqlExecutionException.FromPersisted(failure);
            }
            else if (failure is SqlPlanningException planning)
            {
                failure = planning.LocateUsingColumn(text);
            }
            else if (failure is SqlExecutionException { InnerException: DatabaseTypeException } execution)
            {
                failure = execution.LocateCollationName(text);
            }
        }
        var located = LocateFailure(failure, location, expression is SqlTransactionExpression { SavepointName: not null });
        if (!ReferenceEquals(located, original)) { throw located; }
    }

    private static DatabaseException LocateFailure(DatabaseException failure, Location? location, bool namedControl)
    {
        // The abort path retains this exact coded cause (#1364). Location attachment must not
        // substitute another exception for a storage failure already recorded on the transaction.
        if (failure.Diagnostics is [{ Code: "CS04005" or "CS06041" or "CK06003" }, ..]
            || SqlDatabase.IsStorageFailure(failure)) { return failure; }
        if (failure is SqlConstraintViolationException constraint) { return constraint.At(location); }
        if (failure is SqlExecutionException execution) { return execution.At(location); }
        if (failure is SqlEvaluationException evaluation) { return evaluation.At(location); }
        if (failure is SqlPlanningException planning) { return planning.At(location); }
        if (failure is SqlFunctionResultMismatchException mismatch) { return mismatch.At(location); }
        if (location is null || failure.Diagnostics.TrueForAll(diagnostic => diagnostic.Start is not null)) { return failure; }
        // Child failures already translated by the preceding catch keep their authored type.
        if (failure is not (SqlCatalogException or DatabaseObjectLockedException) && failure.GetType() != typeof(DatabaseException)) { return failure; }
        var located = failure.Diagnostics.MapToArray(diagnostic => diagnostic.Start is not null ? diagnostic : new Diagnostic
        {
            Code = diagnostic.Code, Message = diagnostic.Message, Severity = diagnostic.Severity,
            Start = location.Start, End = location.End, Line = location.StartLine, Location = DiagnosticLocation.Absolute,
        });
        if (failure is DatabaseObjectLockedException ownership)
        { return new DatabaseObjectLockedException(ownership.ObjectName, ownership.OwningSchema, ownership.Operation, ownership.Message, located[0]); }
        if (failure is SqlCatalogException)
        { return new SqlCatalogException(located[0].Code!, failure.Message, failure, located[0]); }
        return new DatabaseException(failure.Message, located,
            namedControl && failure.Diagnostics is [{ Code: "CK04009" }, ..] ? failure.InnerException : failure);
    }

    private void TraceStatementCompletion(SqlQueryRequest request, SqlStatementMetrics? previousMetrics)
    {
        // Metrics are already owned by execution. Keep reporting locals out of the async
        // state machine: Debug hoists them, increasing the allocation even while tracing is off.
        if (_lastStatementMetrics is { } metrics && !ReferenceEquals(metrics, previousMetrics))
        {
            if (metrics.IsPlanned)
            {
                SqlDatabaseEventSource.Log.StatementPlanned(_database.Name, metrics);
            }
            if (metrics.SelfCommits > 0)
            {
                SqlDatabaseEventSource.Log.DdlSelfCommitted(_database.Name, request.Statement.SqlExpression.CommandType);
            }
        }
    }

    /// <summary>
    /// Reports whether a request normally commits its own catalog changes. In an explicit
    /// transaction the session can instead stage one existing function's replacement.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <returns>True for a <c>CREATE</c>, <c>ALTER</c>, <c>DROP</c> or <c>TRUNCATE</c> statement.</returns>
    private static bool IsSelfCommitting(SqlQueryRequest request)
        => request.Statement.SqlExpression.CommandType is
            SqlQueryCommandType.Create or SqlQueryCommandType.Alter or SqlQueryCommandType.Drop or SqlQueryCommandType.Truncate;

    /// <summary>
    /// Reports whether a failed request is a self-committing statement that had committed at
    /// least one catalog change a reopened database shows when it failed: the executor records
    /// each catalog self-commit that publishes, alters or removes a definition on the statement's
    /// metrics once its commit returned. Such a statement's failure on an offline storage is
    /// unconfirmed, because what it committed survives the reopen; a DDL statement that committed
    /// no such change is refused, like any other statement (#1272), even after durable steps
    /// nothing can reach (CREATE TABLE's identity reservation, index trees no catalog entry
    /// describes yet). Before #1272 every DDL statement that met an offline storage was reported as
    /// unconfirmed, even one a concurrent failure refused before it wrote anything.
    /// </summary>
    /// <param name="request">The failed request.</param>
    /// <param name="previousMetrics">The session's last metrics before the request ran.</param>
    /// <returns>True when the statement committed a visible catalog change before it failed.</returns>
    private bool SelfCommitted(SqlQueryRequest request, SqlStatementMetrics? previousMetrics)
        => IsSelfCommitting(request)
            && _lastStatementMetrics is { SelfCommits: > 0 } metrics
            && !ReferenceEquals(metrics, previousMetrics);

    private ValueTask<DatabaseResult> ExecuteStatementAsync(SqlQueryRequest request, CancellationToken cancellationToken, SqlCatalogScriptPublication? scriptReceipt)
        => IsSelfCommitting(request) && CurrentTransaction is null
            ? ExecuteMetadataStatementAsync(request, cancellationToken, scriptReceipt)
            : ExecuteStatementCoreAsync(request, cancellationToken, scriptReceipt);

    // Each attempt is its own auto-commit transaction, which takes the definition lease again.
    private async ValueTask<DatabaseResult> ExecuteMetadataStatementAsync(SqlQueryRequest request, CancellationToken cancellationToken, SqlCatalogScriptPublication? scriptReceipt)
    {
        var previousMetrics = _lastStatementMetrics;
        while (true)
        {
            try { return await ExecuteStatementCoreAsync(request, cancellationToken, scriptReceipt).ConfigureAwait(false); }
            catch (SqlDefinitionChangedException) when (CanRebind(request, previousMetrics))
            {
                PrepareRetry(cancellationToken);
            }
        }
    }

    private bool CanRebind(SqlQueryRequest request, SqlStatementMetrics? previousMetrics)
    {
        if (SelfCommitted(request, previousMetrics)) { return false; }
        // Twice in the same catalog means the transaction still sees a retired owner. If a
        // publication was not over at the first failure, the second snapshot cannot see what it
        // replaces. The second attempt then waits for the publisher's lock, and a third one decides.
        var generation = _database.Catalog.BindingGeneration;
        if (_failedGeneration == generation)
        {
            if (!_failedDuringPublication) { return false; }
            _failedDuringPublication = false;
            return true;
        }
        _failedGeneration = generation;
        _failedDuringPublication = _database.Catalog.IsPublishingReplacement;
        return true;
    }

    private void PrepareRetry(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReleaseStatementResources(_lastStatementMetrics);
        ResultPreparation?.Reset();
    }

    // A statement that rewrites definitions takes the definition lease exclusive; other DDL
    // takes it shared. A drop of a definition checks dependencies against a stable directory.
    private static bool IsDefinition(SqlQueryRequest request)
        => request.Statement.SqlExpression
            is SqlCreateFunctionExpression or SqlDropFunctionExpression or SqlCreateDomainExpression or SqlDropDomainExpression
                or SqlCreateEnumExpression or SqlAlterEnumExpression or SqlDropTypeExpression
                or SqlCreateSchemaExpression or SqlDropSchemaExpression or SqlCreateViewExpression or SqlDropViewExpression;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<DatabaseResult> ExecuteStatementCoreAsync(SqlQueryRequest request, CancellationToken cancellationToken, SqlCatalogScriptPublication? scriptReceipt)
    {
        if (request.Statement.SqlExpression is not SqlTransactionExpression { CommandType: SqlQueryCommandType.Rollback or SqlQueryCommandType.RollbackToSavepoint }
            || request.Statement.FirstError is not null)
        { ThrowIfPartialUndoPending(); }
        // Typed requests may be constructed directly from a parser result rather
        // than FromSql. Never execute an error-recovery AST (notably ROLLBACK TO
        // must not become a full ROLLBACK when its name or suffix is malformed).
        if (request.Statement.FirstError is { } error)
        {
            if (error.Code is "CS00006" or "CS00007")
            {
                SqlDatabaseEventSource.Log.StatementTooComplex(_database.Name, request.Statement.ExpressionNestingDepth);
            }
            string failure = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.ExecuteStatementCoreAsyncFailure, error.Code, error.Message);
            if (error.Code == "CS00007")
            {
                throw SqlEvaluationException.StatementTooComplex(new InsufficientExecutionStackException(failure));
            }
            throw new DatabaseParseException(failure, request.Statement.Diagnostics);
        }

        // A typed request was parsed by its caller, possibly with a higher nesting limit than
        // this engine's. The parser recorded how deep the statement nests, so the engine's
        // limit holds on this seam too, exactly as if the engine had parsed the text (#1151).
        // A statement over a subquery taken out of a parsed statement has no parser's measure
        // and is held to the depth of its own tree, which is what the walks below recurse over.
        if (request.Statement.ExpressionNestingDepth > _parserOptions.ExpressionNestingLimit)
        {
            SqlDatabaseEventSource.Log.StatementTooComplex(_database.Name, request.Statement.ExpressionNestingDepth);
            var diagnostic = NestingLimitDiagnostic(request.Statement.ExpressionNestingDepth);
            throw new DatabaseParseException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecuteStatementCoreAsyncFailure, diagnostic.Code, diagnostic.Message), [diagnostic]);
        }

        // Control commands bind to the session before an auto-commit context is
        // opened. Their result follows the ordinary query/wire diagnostic path.
        if (request.Statement.SqlExpression is SqlTransactionExpression control)
        {
            if (control.CommandType == SqlQueryCommandType.SetConstraints && CurrentTransaction?.ReplacementDefinitions is not null)
            { return TransactionDiagnostic("CS04003", ErrorMessages.FunctionReplacementTransaction); }
            // Control requests bypass the executor, but their maps obey the same contract.
            if (control.SavepointName is null) { _ = SqlQueryExecutor.NormalizeParameters(request.Parameters); }
            _lastStatementMetrics = null;
            // Control commands have a fixed, zero-count completion, including COMMIT.
            if (control.SavepointName is null && ResultPreparation is { } preparation)
            {
                await preparation.PrepareAsync(new SqlQueryResult(DatabaseResultStatus.Success, 0), cancellationToken).ConfigureAwait(false);
            }
            return await ExecuteTransactionControlAsync(control, request.Parameters, cancellationToken).ConfigureAwait(false);
        }

        // A failed statement undoes its bracket. An INSERT SELECT with more than one
        // bracket also rolls back its private savepoint. The transaction keeps prior work.
        // A transaction that is ending or fenced by partial undo cannot accept a statement
        // or silently fall through to autocommit (#1225).
        if (_statementTransaction is { } transaction)
        {
            if (request.Statement.SqlExpression is SqlCopyToExpression)
            { throw new SqlExecutionException("CS04075", ErrorMessages.CopyExplicitTransaction); }
            // The admission also keeps a commit from starting while the statement runs. A rollback
            // may still end the transaction underneath it (a host's rollback of a wire session's
            // transaction): the statement then fails, and the kernel applies nothing for it.
            if (!transaction.TryBeginStatement())
            {
                throw transaction.CreateStatementRefusal();
            }

            try
            {
                if (transaction.ReplacementDefinitions?.RetiredImage is not null)
                { throw new SqlExecutionException(SqlExecutionException.SerializationFailureCode, ErrorMessages.FunctionReplacementConflict); }
                await transaction.StartDataStatementAsync().ConfigureAwait(false);
                // Fence the transaction before any definition work, including
                // staged function replacements and refused DDL attempts.
                // A refused DDL attempt returns here before it requests the definition lease.
                if (IsSelfCommitting(request)) { transaction.HasPrivateBindings = true; }
                SqlSystemViews.EnsureReadOnly(request.Statement.SqlExpression);
                if (request.Statement.SqlExpression is SqlTruncateExpression)
                {
                    return TransactionDiagnostic("CS04066", ErrorMessages.TruncateExplicitTransaction);
                }
                if (request.Statement.SqlExpression is SqlCreateFunctionExpression { OrReplace: true })
                {
                    if (!transaction.CanStageReplacement)
                    { return TransactionDiagnostic("CS04003", ErrorMessages.FunctionReplacementTransaction); }
                }
                else if (IsSelfCommitting(request))
                {
                    return TransactionDiagnostic("CS04003",
                        ErrorMessages.StatementCoreAsyncDatabaseResult);
                }

                if (request.Statement.SqlExpression is (SqlInsertExpression or SqlUpdateExpression or SqlDeleteExpression or SqlMergeExpression)
                    && !transaction.TryStartWrite())
                { return TransactionDiagnostic("CS04003", ErrorMessages.FunctionReplacementTransaction); }

                TransactionContext? snapshotPin = null;
                var lockMark = StartTry(transaction.Context);

                try
                {
                    snapshotPin = await BeginSnapshotPinAsync(transaction.Context, cancellationToken).ConfigureAwait(false);

                    // The scope captures the statement's snapshot after the pin began, so the pin's
                    // floor is at or below the statement's (#1363). It runs under the transaction's own
                    // context, not a pinned view: anything phase two reads through that context's
                    // snapshot must see writers that committed while the statement waited for a lock
                    // (a cascade's index deletes did, until #1370 matched them by stamps).
                    var scope = new SqlStatementContext(transaction.Context, _coordinator, _provisioningSchema,
                        _database.Name.ToString(), transaction.CatalogSnapshot, transactionStart: transaction.TransactionStart,
                        resultPreparation: ResultPreparation, authorizationSession: this);
                    scope.Metrics.IsInTransaction = true;
                    _lastStatementMetrics = scope.Metrics;
                    var result = request.Statement.SqlExpression is SqlCreateFunctionExpression replacement
                        ? await StageReplacementAsync(transaction, request, replacement, scope, lockMark, cancellationToken).ConfigureAwait(false)
                        : await ExecuteDataOrExplainAsync(request, scope, cancellationToken,
                            !transaction.HasPrivateBindings && request.IsSessionText && _provisioningSchema is null && scriptReceipt is null
                                ? _database.PlanCache : null).ConfigureAwait(false);
                    // The transaction or the database can end on another thread while the statement runs.
                    // Its rows, counts and affected rows are complete only if neither has begun to end.
                    if (!transaction.CanPublishResult)
                    {
                        return await RefuseEndedReadAsync(result, transaction.CreateStatementRefusal()).ConfigureAwait(false);
                    }
                    return result;
                }
                // One catch for the three cases: another catch variable would allocate on every statement.
                catch (Exception exception) when (exception is TransactionDeadlockException || SqlDatabase.IsStorageFailure(exception)
                    || transaction.EndedBefore(exception))
                {
                    if (transaction.EndedBefore(exception)) { throw DatabaseFailure.ReportEnd(transaction.CreateStatementRefusal(), exception); }
                    if (SqlDatabase.IsStorageFailure(exception))
                    {
                        throw transaction.RecordStorageFailure(_database.TranslateFailure(exception));
                    }
                    // Statement atomicity retains earlier work and locks. The caller
                    // must roll the victim transaction back before retrying it.
                    NoteLostTry(exception, transaction);
                    throw SqlExecutionException.Deadlock((TransactionDeadlockException)exception);
                }
                catch (Exception exception) when (exception is TransactionLockTimeoutException
                    || (exception is OperationCanceledException && _statementTimer?.IsCancellationRequested == true
                        && !_statementCallerToken.IsCancellationRequested))
                {
                    // The executor has rolled back any failed physical bracket before this catch.
                    // Ordinary caller cancellation retains its prior locking contract.
                    // Preserve grants from earlier statements, and never release an offline or
                    // abandoned writer's locks while recovery/deferred undo still owns its data.
                    if (!_database.IsOffline) { _coordinator.LockManager.ReleaseSince(lockMark); }
                    throw;
                }
                catch (Exception exception) when (NoteLostTry(exception, transaction) || exception is TransactionAbortedException)
                {
                    if (exception is not TransactionAbortedException) { throw; }
                    throw DatabaseTransactionAbortedException.CreateEngineAbort(SqlDatabaseTransaction.AbortedCode, (TransactionAbortedException)exception);
                }
                finally
                {
                    if (transaction.HasStorageFailure)
                    {
                        await ReleaseFailedStatementAsync(snapshotPin, transaction).ConfigureAwait(false);
                    }
                    else { await EndTryAsync(snapshotPin, transaction.Context, cancellationToken).ConfigureAwait(false); }
                }
            }
            finally
            {
                transaction.EndStatement();
            }
        }

        // Auto-commit semantics: a one-statement manager transaction, so
        // visibility and conflict semantics are identical to the explicit path.
        SqlSystemViews.EnsureReadOnly(request.Statement.SqlExpression);
        var transactionStart = (_database.Engine.EngineOptions.TimeProvider ?? TimeProvider.System).GetUtcNow();
        TransactionContext context;
        try
        {
            // DDL waits for the definition lease before it binds, so its transaction is read
            // committed and its statement snapshot is captured after the grant.
            context = TakeWaited() ?? await _coordinator.BeginAsync(IsSelfCommitting(request) ? IsolationLevel.ReadCommitted : _isolationLevel,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (_database.TranslateFailure(exception) is var offline && !ReferenceEquals(offline, exception))
        {
            // Refused before the statement wrote anything, a self-committing one included.
            throw offline;
        }

        TransactionContext? definitionPin = null;
        try
        {
            if (IsSelfCommitting(request))
            {
                // The lease comes before the statement binds and before its object locks. DROP
                // SCHEMA and ALTER or DROP SEQUENCE take it in the executor after their object
                // locks, so their wait for a writer never holds the lease.
                if (request.Statement.SqlExpression is not (SqlDropSchemaExpression or SqlAlterSequenceExpression or SqlDropSequenceExpression))
                {
                    await SqlDdlInterlock.EnterDefinitionsAsync(_coordinator.LockManager, context.Sequence, IsDefinition(request),
                        _database.Name.ToString(), cancellationToken).ConfigureAwait(false);
                }
                definitionPin = await _coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false);
            }
            // A statement that began again keeps its transaction, whose own snapshot is the one of the first try.
            var scope = new SqlStatementContext(context, _coordinator, _provisioningSchema,
                _database.Name.ToString(), null, _ddlLockOwner, ProvisioningProgress, scriptReceipt, transactionStart, ResultPreparation,
                _tries == 0 ? null : context.CaptureCommittedSnapshot(), authorizationSession: this);
            _lastStatementMetrics = scope.Metrics;
            var cache = request.IsSessionText && _provisioningSchema is null && scriptReceipt is null
                ? _database.PlanCache : null;
            _mayBeginAgain = !IsSelfCommitting(request);
            StartTry(context);
            var result = await ExecuteDataOrExplainAsync(request, scope, cancellationToken, cache).ConfigureAwait(false);
            _mayBeginAgain = false;
            if (result is SqlSpilledResultSet spilled)
            { return await CompleteSpilledStatementAsync(spilled, request, context, scriptReceipt, cancellationToken).ConfigureAwait(false); }
            if (scriptReceipt is { } receipt && !IsSelfCommitting(request) && result.Status == DatabaseResultStatus.Success)
            {
                await CompleteScriptStatementAsync(result, context, receipt, cancellationToken).ConfigureAwait(false);
            }
            if (context.BeforeCommit is { } validate)
            {
                await validate(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            // Execution is complete: disarm the statement deadline before entering commit.
            // The linked caller token is also absent from the commit, as #1246 requires.
            _statementTimer?.CancelAfter(Timeout.InfiniteTimeSpan);
            // Catalog DDL has already committed and finished its mandatory cleanup.
            // Deliver that result even if the caller canceled after the durable commit.
            // Execution completed: auto-commit owns the end from here, as in every model.
            await _coordinator.CommitAsync(context).ConfigureAwait(false);
            return result;
        }
        catch (TransactionCommitUnconfirmedException exception)
        {
            // The statement committed; only the durability of its commit record is unconfirmed.
            throw _database.CreateUnconfirmedCommit(exception);
        }
        catch (Exception exception)
        {
            await EndAutoCommitTryAsync(context, exception, cancellationToken).ConfigureAwait(false);
            if (exception is TransactionDeadlockException) { throw SqlExecutionException.Deadlock((TransactionDeadlockException)exception); }
            if (exception is not TransactionAbortedException) { throw; }
            throw DatabaseTransactionAbortedException.CreateEngineAbort(SqlDatabaseTransaction.AbortedCode, (TransactionAbortedException)exception);
        }
        finally
        {
            if (definitionPin is not null) { await ReleaseSnapshotPinAsync(definitionPin).ConfigureAwait(false); }
        }
    }

    // Only spilled results need an owner if publication or commit fails after evaluation.
    // Keep this cleanup out of the fitting statement state machine.
    private async Task<DatabaseResult> CompleteSpilledStatementAsync(SqlSpilledResultSet result, SqlQueryRequest request,
        TransactionContext context, SqlCatalogScriptPublication? scriptReceipt, CancellationToken cancellationToken)
    {
        try
        {
            if (scriptReceipt is { } receipt && !IsSelfCommitting(request))
            { await CompleteScriptStatementAsync(result, context, receipt, cancellationToken).ConfigureAwait(false); }
            if (context.BeforeCommit is { } validate)
            {
                await validate(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            _statementTimer?.CancelAfter(Timeout.InfiniteTimeSpan);
            await _coordinator.CommitAsync(context).ConfigureAwait(false);
            return result;
        }
        catch (Exception exception) { result.DisposeAfterFailure(exception); throw; }
    }

    private static async Task<DatabaseResult> RefuseEndedReadAsync(DatabaseResult result, DatabaseException refusal)
    {
        if (result is DatabaseResultSet rows) { await rows.DisposeAsync().ConfigureAwait(false); }
        throw refusal;
    }

    private async Task<DatabaseResult> StageReplacementAsync(SqlDatabaseTransaction transaction, SqlQueryRequest request,
        SqlCreateFunctionExpression create, SqlStatementContext scope, LockStatementMark mark, CancellationToken cancellationToken)
    {
        var definitions = _database.Definitions;
        try
        {
            // The transaction keeps the exclusive lease until it ends, so its COMMIT already
            // holds it. A failed staging attempt gives it back with its other grants.
            await SqlDdlInterlock.EnterDefinitionsAsync(_coordinator.LockManager, transaction.Context.Sequence,
                definition: true, _database.Name.ToString(), cancellationToken).ConfigureAwait(false);
            definitions.EnsureDefinitions(cancellationToken);
            var planner = new SqlPlanner(_database.Catalog, SqlQueryExecutor.NormalizeParameters(request.Parameters),
                definitions.Functions, cancellationToken, scope);
            _ = planner.Plan(create, scope.Snapshot, expressionNestingLimit: _parserOptions.ExpressionNestingLimit);
            scope.Metrics.IsPlanned = true;
            var executor = new SqlPlanExecutor(_database.DataStorage, _database.Catalog, _database.IndexManager, definitions);
            ulong generation = _database.Catalog.DdlGeneration;
            var prepared = executor.PrepareReplacement(create, scope.WithSession(this), cancellationToken);
            var result = await scope.PrepareResultAsync(new SqlQueryResult(DatabaseResultStatus.Success, 0), cancellationToken).ConfigureAwait(false);
            new SqlFunctionReplacement(_database, transaction, generation, prepared.Previous, prepared.Replacement, prepared.Candidate)
                .Stage(_coordinator, cancellationToken);
            return result;
        }
        catch (SqlDefinitionChangedException) { throw; }
        catch
        {
            if (!_database.IsOffline && transaction.Context.State == TransactionState.Active &&
                !TransactionCoordinator.IsPartialUndoPending(transaction.Context))
            { _coordinator.LockManager.ReleaseSince(mark); }
            throw;
        }
    }

    private Task<DatabaseResult> ExecuteDataOrExplainAsync(SqlQueryRequest request, SqlStatementContext scope, CancellationToken cancellationToken,
        SqlPlanCache? cache = null)
        => request.Statement.SqlExpression is SqlSelectExpression { Locking: not null }
            or SqlExplainExpression { Analyze: true, Statement: SqlSelectExpression { Locking: not null } }
            ? ExecuteLockingReadAsync(request, scope, cancellationToken)
            : ExecuteDataOrExplainCoreAsync(request, scope, cancellationToken, cache);

    // A statement mark cannot downgrade a pre-existing shared grant. Keep the
    // kernel scope through EXPLAIN ANALYZE and wire encoding, both of which
    // can fail after the last grant. The session already owns admission here.
    private async Task<DatabaseResult> ExecuteLockingReadAsync(SqlQueryRequest request,
        SqlStatementContext scope, CancellationToken cancellationToken)
    {
        var context = scope.Transaction;
        var marker = await _coordinator.CreateSavepointAsync(context, cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await ExecuteDataOrExplainCoreAsync(request, scope, cancellationToken).ConfigureAwait(false);
            result = await scope.PrepareResultAsync(result, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (CurrentTransaction is { CanPublishResult: false } transaction)
            { return await RefuseEndedReadAsync(result, transaction.CreateStatementRefusal()).ConfigureAwait(false); }
            await _coordinator.ReleaseSavepointAsync(context, marker).ConfigureAwait(false);
            return result;
        }
        catch (SqlDefinitionChangedException) when (context.State == TransactionState.Active && !_database.IsOffline)
        {
            // The statement continues with another plan. Keep its row and table grants.
            await _coordinator.ReleaseSavepointAsync(context, marker).ConfigureAwait(false);
            throw;
        }
        catch
        {
            if (context.State != TransactionState.Active)
            {
                // An owner ended directly by the host no longer has a marker.
                // Remove any late grant after the coordinator's final release.
                _coordinator.LockManager.ReleaseAll(context.Sequence);
            }
            // A rollback or a close that has begun takes the scope back with the transaction.
            else if (!_database.IsOffline && !_database.IsClosed && CurrentTransaction is not { CanPublishResult: false })
            {
                await _coordinator.RollbackToSavepointAsync(context, marker).ConfigureAwait(false);
                await _coordinator.ReleaseSavepointAsync(context, marker).ConfigureAwait(false);
            }
            throw;
        }
    }

    private Task<DatabaseResult> ExecuteDataOrExplainCoreAsync(SqlQueryRequest request, SqlStatementContext scope, CancellationToken cancellationToken,
        SqlPlanCache? cache = null)
    {
        if (_userChange is { } change)
        {
            return change.ExecuteAsync(_database.Principals, scope, cancellationToken);
        }
        if (request.Statement.SqlExpression is not SqlExplainExpression explain)
        {
            if (ResultPreparation is not null && IsSelfCommitting(request))
            {
                return ExecuteSelfCommittingResultAsync(request, scope, cancellationToken);
            }
            var execution = _executor.ExecuteAsync(request, scope, cancellationToken, this, cache);
            // Reads encode during delivery. Embedded execution keeps its direct task path.
            return ResultPreparation is not null && request.Statement.SqlExpression.CommandType is
                SqlQueryCommandType.Insert or SqlQueryCommandType.Update or SqlQueryCommandType.Delete or SqlQueryCommandType.Merge
                    ? PrepareExecutionResultAsync(execution, scope, cancellationToken) : execution;
        }

        cancellationToken.ThrowIfCancellationRequested();
        SqlSystemViews.EnsureReadOnly(explain.Statement);
        if (explain.Analyze && explain.Statement is not SqlQueryBodyExpression)
        {
            throw new SqlExecutionException(SqlExecutionException.UnsupportedCode,
                ErrorMessages.ExplainAnalyzeSelectOnly, location: explain.Location);
        }
        var parameters = SqlQueryExecutor.NormalizeParameters(request.Parameters);
        _database.Definitions.EnsureDefinitions(cancellationToken);
        var definitions = (CurrentTransaction?.ReplacementDefinitions ?? _database.Definitions).ForStatement();
        var functions = definitions.CaptureFunctions(out var valueSpillMode);
        var planner = new SqlPlanner(_database.Catalog, parameters, functions, cancellationToken, scope);
        try
        {
            using var jsonPlanning = SqlJsonPathExecution.BeginPlanning(scope.Metrics, _database.Definitions.StatementMemoryBudget, cancellationToken);
            var plan = planner.Plan(explain.Statement, scope.Snapshot, out _, _parserOptions.ExpressionNestingLimit, definitions);
            var sequenceUsage = plan.SequenceUsage;
            if (plan is SqlSequenceScopePlan sequenceScope) { plan = sequenceScope.Input; }
            var executor = new SqlPlanExecutor(_database.DataStorage, _database.Catalog, _database.IndexManager, definitions, valueSpillMode, planner.UsesSqlFunctions && definitions.HasQueryFunctions);
            plan = executor.Cost(plan, scope, cancellationToken, ForceHeapForCoveredReads);
            scope.Metrics.IsPlanned = true;
            if (explain.Analyze)
            {
                scope.Metrics.BeginAnalysis();
                return ExecuteExplainAnalyzeAsync(executor, plan, scope, request.Statement.Diagnostics, cancellationToken, sequenceUsage);
            }
            var result = SqlPlanner.Describe(sequenceUsage is null ? plan : new SqlSequenceScopePlan(plan, sequenceUsage), request.Statement.Diagnostics,
                allowHashSpill: _database.Engine.TempSpace is not null && _database.Definitions.StatementMemoryBudget >= 262144, catalog: _database.Catalog);
            return Task.FromResult<DatabaseResult>(result);
        }
        catch (SqlUnsupportedQueryException exception)
        {
            return Task.FromResult<DatabaseResult>(new SqlQueryResult(DatabaseResultStatus.Error, affectedCount: 0, [.. exception.Diagnostics]));
        }
    }

    private async Task<DatabaseResult> ExecuteExplainAnalyzeAsync(SqlPlanExecutor executor, SqlPlan plan,
        SqlStatementContext scope, IEnumerable<Diagnostic> diagnostics, CancellationToken cancellationToken, SqlSequenceUsage? sequenceUsage)
    {
        await using var result = (DatabaseResultSet)await (sequenceUsage is not null ? _executor.ExecuteSequencesAsync(executor, plan, scope, this, cancellationToken, sequenceUsage)
            : executor.ExecuteRootAsync(plan, scope, cancellationToken, this)).ConfigureAwait(false);
        // Drain the SELECT before returning its description; dispose its ordinary result on every exit.
        await foreach (var row in result.GetRowsAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int ordinal = 0; ordinal < row.FieldCount; ordinal++) { _ = row.GetValue(ordinal); }
        }
        return SqlPlanner.Describe(sequenceUsage is null ? plan : new SqlSequenceScopePlan(plan, sequenceUsage), diagnostics, scope.Metrics,
            allowHashSpill: _database.Engine.TempSpace is not null && _database.Definitions.StatementMemoryBudget >= 262144, catalog: _database.Catalog);
    }

    private static async Task<DatabaseResult> PrepareExecutionResultAsync(Task<DatabaseResult> execution,
        SqlStatementContext scope, CancellationToken cancellationToken)
        => await scope.PrepareResultAsync(await execution.ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    private async Task<DatabaseResult> ExecuteSelfCommittingResultAsync(SqlQueryRequest request,
        SqlStatementContext scope, CancellationToken cancellationToken)
    {
        // CTAS prepares its row count after copying and before catalog publication.
        if (request.Statement.SqlExpression is SqlCreateTableAsExpression)
        {
            return await _executor.ExecuteAsync(request, scope, cancellationToken, this).ConfigureAwait(false);
        }
        // The remaining DDL statements return only a zero-count completion. Prepare that fixed
        // result before invoking the executor: catalog publication may commit inside execution.
        var prepared = await scope.PrepareResultAsync(new SqlQueryResult(DatabaseResultStatus.Success, 0), cancellationToken).ConfigureAwait(false);
        var result = await _executor.ExecuteAsync(request, scope, cancellationToken, this).ConfigureAwait(false);
        return result.Status == DatabaseResultStatus.Success ? prepared : result;
    }

    private async ValueTask CompleteScriptStatementAsync(DatabaseResult result, TransactionContext transaction, SqlCatalogScriptPublication receipt, CancellationToken cancellationToken)
    {
        if (result is DatabaseResultSet rows)
        {
            await foreach (var row in rows.GetRowsAsync(cancellationToken).ConfigureAwait(false)) { _ = row; }
        }
        await SqlScriptDataReceipt.AppendAsync(_database, transaction, receipt, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Begins the snapshot pin of a statement in a <see cref="IsolationLevel.ReadCommitted"/>
    /// transaction: a snapshot transaction of its own, begun before the statement captures its
    /// snapshot, as the Documents, Graph and Blob operations begin theirs.
    /// </summary>
    /// <param name="transaction">The explicit transaction's context.</param>
    /// <param name="cancellationToken">Observed by the begin.</param>
    /// <returns>The pin, or null when the transaction's snapshot is fixed at its begin.</returns>
    /// <remarks>
    /// <para>
    /// The version purge reclaims below the transaction manager's prune bound, to which a
    /// read-committed transaction adds only its own sequence: its snapshot is captured afresh on
    /// every access. The statement's snapshot keeps the floor of the moment it was captured, which
    /// can be lower, because a writer that began before this transaction was still in flight then.
    /// Once that writer commits, nothing but this pin keeps the purge from reclaiming the versions
    /// it tombstoned while the statement still reads them, which would drop those rows from the
    /// statement's result. The pin's snapshot is captured first, so its floor is at or below the
    /// statement's, and at or below that of any snapshot the transaction's context captures later
    /// in the statement (#1363).
    /// </para>
    /// <para>
    /// The pin only holds the bound. The statement still runs under the transaction's own context,
    /// never a <see cref="TransactionContext.PinStatementSnapshot"/> view. Under the first cut's
    /// view, a cascade that waited for a child row's writer matched the child's index entries
    /// through the statement's older snapshot, found nothing, and left the deleted child's unique
    /// entry live. Since #1370 the index delete matches the reference's live entry by its stamps,
    /// not through any snapshot.
    /// </para>
    /// </remarks>
    private async ValueTask<TransactionContext?> BeginSnapshotPinAsync(TransactionContext transaction, CancellationToken cancellationToken)
        => transaction.IsolationLevel == IsolationLevel.ReadCommitted
            ? await _coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false)
            : null;

    // Error-only async work stays outside the statement's normal state machine. The finally
    // already has a non-generic ValueTask awaiter, so this adds no field per successful statement.
    private async ValueTask ReleaseFailedStatementAsync(TransactionContext? snapshotPin, SqlDatabaseTransaction transaction)
    {
        Exception? cleanupFailure = null;
        try { await ReleaseSnapshotPinAsync(snapshotPin).ConfigureAwait(false); }
        catch (Exception failure) { cleanupFailure = failure; }
        await transaction.AbortStorageFailureAsync(cleanupFailure).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends a statement's snapshot pin, on every path out of the statement. It always ends rolled
    /// back, with no token: it wrote nothing. On an offline database it touches nothing (#1243),
    /// and the reopen's recovery aborts it, as it does the auto-commit context below.
    /// </summary>
    /// <param name="snapshotPin">The pin, or null when the statement has none.</param>
    private async ValueTask ReleaseSnapshotPinAsync(TransactionContext? snapshotPin)
    {
        if (snapshotPin?.State == TransactionState.Active && !_database.IsOffline)
        {
            try { await _coordinator.RollbackAsync(snapshotPin, CancellationToken.None).ConfigureAwait(false); }
            // The close of the database ends the pin itself. It must not replace the statement's outcome.
            catch (ObjectDisposedException) when (_database.IsClosed) { }
        }
    }

    /// <summary>
    /// Rolls a failed auto-commit statement's transaction back while it is still active. On an
    /// offline database it touches nothing (#1243): the undo could write nothing, its refusal
    /// would replace the statement's own failure, and the reopen's recovery aborts the
    /// transaction, which has no commit record.
    /// </summary>
    private async ValueTask RollbackAutoCommitAsync(TransactionContext context)
    {
        if (context.State == TransactionState.Active && !_database.IsOffline)
        {
            try { await _coordinator.RollbackAsync(context, CancellationToken.None).ConfigureAwait(false); }
            // The close of the database ends the transaction itself. It must not replace the statement's outcome.
            catch (ObjectDisposedException) when (_database.IsClosed) { }
        }
    }

    /// <summary>
    /// The <c>CS00006</c> a typed request gets when its statement nests deeper than this engine's
    /// limit: the diagnostic the engine's own parse of the text would have reported, without its
    /// position, which only a parse finds.
    /// </summary>
    private Diagnostic NestingLimitDiagnostic(int depth) => new()
    {
        Code = "CS00006",
        Message = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.NestingLimitDiagnosticDiagnostic, depth, _parserOptions.ExpressionNestingLimit),
        Severity = DiagnosticSeverity.Error,
        Location = DiagnosticLocation.Absolute,
    };

    // Dispatch before creating either async state machine: named failure translation must
    // add no fields or allocations to an ordinary BEGIN/COMMIT/ROLLBACK control frame.
    private ValueTask<DatabaseResult> ExecuteTransactionControlAsync(
        SqlTransactionExpression control, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
        => control.CommandType == SqlQueryCommandType.SetConstraints
            ? ExecuteSetConstraintsAsync(control, cancellationToken)
            : control.SavepointName is { } name
            ? ExecuteSavepointControlAsync(control, name, parameters, cancellationToken)
            : ExecuteWholeTransactionControlAsync(control, cancellationToken);

    private async ValueTask<DatabaseResult> ExecuteSavepointControlAsync(
        SqlTransactionExpression control, string name, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
    {
        try
        {
            _ = SqlQueryExecutor.NormalizeParameters(parameters);
            if (ResultPreparation is { } preparation)
            { await preparation.PrepareAsync(new SqlQueryResult(DatabaseResultStatus.Success, 0), cancellationToken).ConfigureAwait(false); }
            if (control.CommandType == SqlQueryCommandType.Savepoint) { await CreateSavepointAsync(name, cancellationToken).ConfigureAwait(false); }
            else if (control.CommandType == SqlQueryCommandType.ReleaseSavepoint) { await ReleaseSavepointAsync(name, cancellationToken).ConfigureAwait(false); }
            else { await RollbackToSavepointAsync(name, cancellationToken).ConfigureAwait(false); }
        }
        catch (Exception error)
        {
            var reported = DatabaseFailure.TranslateSavepointFailure(_database.TranslateFailure(error), CurrentTransaction?.Context);
            if (DatabaseFailure.IsStorageFailure(reported) && CurrentTransaction is { } failed)
            {
                failed.RecordStorageFailure(reported);
                await failed.AbortStorageFailureAsync().ConfigureAwait(false);
            }
            if (ReferenceEquals(reported, error)) { throw; }
            throw reported;
        }
        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    private async ValueTask<DatabaseResult> ExecuteWholeTransactionControlAsync(
        SqlTransactionExpression control, CancellationToken cancellationToken)
    {
        var transaction = CurrentTransaction;
        bool serializable = control.IsolationLevels.Exists(level => level == SqlTransactionIsolationLevel.Serializable);
        var isolationLevel = control.IsolationLevels.Count == 0 ? _isolationLevel : control.IsolationLevels[^1] switch
        {
            SqlTransactionIsolationLevel.RepeatableRead => IsolationLevel.Snapshot,
            _ => IsolationLevel.ReadCommitted,
        };
        if (control.CommandType == SqlQueryCommandType.SetTransaction)
        {
            if (transaction is null)
            {
                return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0,
                    [new Diagnostic { Code = "CS04071", Message = ErrorMessages.TransactionIsolationOutside, Severity = DiagnosticSeverity.Warning }]);
            }
            ThrowIfTransactionRefuses();
            if (transaction.HasSavepointScope) { return TransactionDiagnostic("CS04074", ErrorMessages.TransactionIsolationSavepoint); }
            if (serializable) { return TransactionDiagnostic("CS04073", ErrorMessages.TransactionSerializable); }
            return transaction.TrySetIsolationLevel(isolationLevel)
                ? new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0)
                : TransactionDiagnostic("CS04072", ErrorMessages.TransactionIsolationLate);
        }
        if (control.CommandType == SqlQueryCommandType.Discard)
        {
            if (transaction is not null) { return TransactionDiagnostic("CS04070", ErrorMessages.DiscardInTransaction); }
            _sequenceState = null;
            _statementTimeout = _initialStatementTimeout;
            _lockTimeout = _initialLockTimeout;
            return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
        }
        if (control.CommandType == SqlQueryCommandType.Begin)
        {
            if (transaction is not null)
            {
                // A transaction that refuses work refuses BEGIN with its own refusal, as the typed
                // BEGIN does; a usable one makes BEGIN state misuse, reported, not thrown.
                ThrowIfTransactionRefuses();
                return TransactionDiagnostic("CS04001", ErrorMessages.TransactionControlAsyncDatabaseResult);
            }

            if (serializable) { return TransactionDiagnostic("CS04073", ErrorMessages.TransactionSerializable); }
            await BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (transaction is null)
            {
                return TransactionDiagnostic("CS04002", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.TransactionControlAsyncDatabaseResult2, control.CommandType.ToString().ToUpperInvariant()));
            }

            // The base ends the transaction whatever the outcome; a COMMIT of a transaction the
            // kernel ended under its caller rolls it back and throws CS04005.
            if (control.CommandType == SqlQueryCommandType.Commit)
            {
                // A cancellation before the root commit starts leaves SQL ROLLBACK
                // available. Once it starts, a validation failure ends the transaction.
                if (transaction.ReplacementDefinitions is not null)
                {
                    await _database.Catalog.WaitForAdmissionAsync(cancellationToken).ConfigureAwait(false);
                }
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    private static DatabaseResult TransactionDiagnostic(string code, string message)
        => new SqlQueryResult(DatabaseResultStatus.Error, affectedCount: 0,
            [new Diagnostic { Code = code, Message = message, Severity = DiagnosticSeverity.Error }]);

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.SqlDatabaseSession _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.SqlDatabaseSession value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Sql.SqlDatabase Database => _target.Database;
        public global::System.TimeSpan? StatementTimeout => _target.StatementTimeout;
        public global::System.TimeSpan? LockTimeout => _target.LockTimeout;
    }
}
