using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// One server-side session pump: drives the protocol state machine
/// (connected → startup → authenticating → ready ⇄ executing → terminated)
/// over a single connection and delegates statement execution to the bound
/// engine session's internal ExecuteStatementAsync entry.
/// </summary>
/// <remarks>
/// An internal sealed leaf of the root <see cref="DatabaseServerSession"/> (concrete-types plan,
/// row 11): the base owns the identity, and the negotiated version and authenticated principal,
/// which the handshake records once each; the engine session is re-exposed typed by a covariant
/// override.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("GraphDatabaseServerSession Id={Id}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Internal.GraphDatabaseServerSession.DebugView))]
internal sealed class GraphDatabaseServerSession : DatabaseServerSession
{
    private static readonly string _errorDatabaseServerSessionAbortFailure = ErrorMessages.DatabaseServerSessionAbortFailure;

    private readonly GraphDatabaseServer _server;
    private readonly IDuplexConnection _connection;
    private readonly GraphDatabaseServerOptions _options;
    private readonly GraphDatabaseEngine _engine;
    private readonly DatabaseAuthenticator _authenticator;
    private readonly CancellationTokenSource _lifetimeSource;
    private readonly long _acceptedTimestamp;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ProtocolChannel? _channel;
    private ProtocolFrameReader? _reader;
    private ProtocolFrameWriter? _writer;
    private GraphDatabaseSession? _databaseSession;
    private Location? _statementLocation;
    private bool _terminalResponseWritten;
    private CancellationTokenSource? _terminalDrainSource;
    private CancellationTokenSource? _terminalDeadlineSource;
    private CancellationTokenRegistration _terminalDrainRegistration;
    private int _teardownClaimed;
    private string _closeReason = GraphDatabaseEventSource.CloseReason.Unknown;

    // Set by Abort before it cancels the lifetime, so the pump can tell the server's own teardown
    // from a transport that closed under it.
    private int _abortRequested;
    private bool _transportDisposed;

    // Per-session fault seams distinguish result materialization from transport I/O.
    internal Action? BeforeResultWrite { get; set; }
    internal Action? BeforeTransportWrite { get; set; }
    internal Action? BeforeTransportFlush { get; set; }

    internal GraphDatabaseServerSession(
        GraphDatabaseServer server,
        IDuplexConnection connection,
        GraphDatabaseServerOptions options,
        GraphDatabaseEngine engine,
        DatabaseAuthenticator authenticator)
    {
        _server = server;
        _connection = connection;
        _options = options;
        _engine = engine;
        _authenticator = authenticator;
        _lifetimeSource = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
        _acceptedTimestamp = GraphDatabaseEventSource.Log.SessionTimestamp();
    }

    /// <inheritdoc />
    public override GraphDatabaseSession? DatabaseSession => _databaseSession;

    /// <summary>
    /// Gets the task that completes when the session pump has fully wound down.
    /// Never faults — the pump owns its errors.
    /// </summary>
    internal Task Completion => _completion.Task;

    /// <summary>
    /// Gets why the session ended, for its <c>SessionClosed</c> event; the pump sets it on the
    /// path that ends it.
    /// </summary>
    internal string CloseReason => _closeReason;

    /// <summary>
    /// Gets the timestamp the session's <c>SessionClosed</c> duration starts from; zero when the
    /// event was disabled at accept.
    /// </summary>
    internal long AcceptedTimestamp => _acceptedTimestamp;

    internal async ValueTask StartAsync(int activeSessions, CancellationToken softStop, CancellationToken hardAbort)
    {
        // Claim teardown before publication. A disposer that finds us in Sessions must
        // wait even if the accept loop has not yet handed control to the pump.
        if (Interlocked.Exchange(ref _teardownClaimed, 1) != 0) { return; }
        bool started = false;
        try
        {
            if (!_server.TryRegisterSession(this, activeSessions)) { return; }
            if (_server.BeforeSessionPump is { } beforePump)
            {
                await beforePump(this).ConfigureAwait(false);
            }

            _ = RunAsync(softStop, hardAbort);
            started = true;
        }
        finally
        {
            if (!started) { await CleanupAsync().ConfigureAwait(false); }
        }
    }

    /// <summary>
    /// Tears the session down immediately: cancels any in-flight execution and
    /// aborts the connection (the drain-budget escalation path).
    /// </summary>
    internal void Abort() => Abort(terminalDeadline: false);

    private void Abort(bool terminalDeadline)
    {
        // Claim abort before cancelling the lifetime: the terminal deadline links back here.
        // No lock is held across cancellation callbacks or transport I/O.
        if (Interlocked.Exchange(ref _abortRequested, 1) != 0) { return; }
        if (terminalDeadline)
        {
            GraphDatabaseEventSource.Log.TerminalDrainTimedOut(this, _options.ShutdownDrainTimeout);
        }
        try
        {
            _lifetimeSource.Cancel();
            _connection.Abort(new ConnectionAbortedException(_errorDatabaseServerSessionAbortFailure));
        }
        catch (ObjectDisposedException)
        {
            // The session already wound down; abort is a no-op.
        }
    }

    /// <inheritdoc />
    /// <remarks>Idempotent: aborting a session that already wound down is a no-op.</remarks>
    protected override async ValueTask DisposeAsyncCore()
    {
        try
        {
            Abort();
        }
        finally
        {
            // Only a session disposed before StartAsync must do its own cleanup.
            if (Interlocked.Exchange(ref _teardownClaimed, 1) == 0)
            {
                await CleanupAsync().ConfigureAwait(false);
            }
            else
            {
                await Completion.ConfigureAwait(false);
            }
        }
    }

    private async Task RunAsync(CancellationToken softStop, CancellationToken hardAbort)
    {
        CancellationTokenRegistration abortRegistration = default;
        try
        {
            // Let the accept loop continue independently of frame processing.
            await Task.Yield();
            abortRegistration = hardAbort.Register(static state => ((GraphDatabaseServerSession)state!).Abort(), this);
            Stream stream = _connection.AsStream();
            _channel = new ProtocolChannel(stream, GraphProtocol.Family, leaveOpen: true, batchWrites: true);
            _reader = _channel.Reader;
            _writer = _channel.Writer;

            if (await HandshakeAsync(softStop).ConfigureAwait(false))
            {
                await ReadyLoopAsync(softStop).ConfigureAwait(false);
            }
        }
        catch (ProtocolException exception)
        {
            // Framing or message-order violation: report and terminate.
            _closeReason = GraphDatabaseEventSource.CloseReason.ProtocolViolation;
            GraphDatabaseEventSource.Log.SessionProtocolViolation(this, exception.Message);
            await TryWriteErrorAsync(ProtocolErrorCode.ProtocolViolation, exception.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ClosedUnderPump(softStop, hardAbort))
        {
            // The transport closed under a blocked read or write: a peer that reset or hung up. The
            // session's lifetime follows the connection's ConnectionClosed, which a duplex transport
            // signals as soon as it sees the close (#1459), so the in-flight operation ends in a
            // cancellation the server did not request. That is a transport outcome (plan D9).
            _closeReason = GraphDatabaseEventSource.CloseReason.TransportFailed;
        }
        catch (OperationCanceledException) when (softStop.IsCancellationRequested && !_lifetimeSource.IsCancellationRequested && _databaseSession is not null)
        {
            // Ready can reach the peer before its explicit flush resumes. If soft stop
            // cancels only that flush, complete frames were written and the terminal notice
            // can still be sent. If it canceled the batch write itself, the faulted writer
            // refuses this best-effort notice rather than append to an uncertain frame stream.
            _closeReason = GraphDatabaseEventSource.CloseReason.Shutdown;
            await TryWriteErrorAsync(ProtocolErrorCode.Unavailable, ErrorMessages.DatabaseServerSessionAbortFailure).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The server stopped or aborted the session mid-frame.
            _closeReason = GraphDatabaseEventSource.CloseReason.Cancelled;
        }
        catch (ObjectDisposedException exception) when (_transportDisposed)
        {
            // A disposed channel is a session fault. No error frame can be sent through
            // that channel, including the generic pump's best-effort Internal response.
            _closeReason = GraphDatabaseEventSource.CloseReason.Faulted;
            GraphDatabaseEventSource.Log.SessionFaulted(this, exception);
        }
        catch (Exception exception) when (TransportCloseReason(exception) is { } reason)
        {
            // The transport failed under the pump: a peer that hung up or reset the connection, or
            // the shutdown's abort. An expected outcome (plan D9), which SessionClosed's reason
            // carries; nothing is reported to the peer.
            _closeReason = reason;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The peer gets an internal error frame only; the event carries the failure.
            _closeReason = GraphDatabaseEventSource.CloseReason.Faulted;
            GraphDatabaseEventSource.Log.SessionFaulted(this, exception);
            await TryWriteErrorAsync(ProtocolErrorCode.Internal, ErrorMessages.ServerSessionRunAsyncValueTask).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await DrainTerminalResponseAsync().ConfigureAwait(false);
                // A write can resume inline before the deadline's abort callback runs.
                if (_terminalDeadlineSource?.IsCancellationRequested == true) { OnTerminalDrainDeadline(); }
                // Detach from the abort signal before the lifetime source is disposed
                // so a late hard abort cannot race a disposed token source.
                await abortRegistration.DisposeAsync().ConfigureAwait(false);
                await _terminalDrainRegistration.DisposeAsync().ConfigureAwait(false);
                _terminalDrainSource?.Dispose();
                _terminalDeadlineSource?.Dispose();
            }
            finally
            {
                await CleanupAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Runs startup, version negotiation, database binding, and the authenticate
    /// exchange under the authentication timeout. Returns true when the session
    /// reached the ready state.
    /// </summary>
    private async Task<bool> HandshakeAsync(CancellationToken softStop)
    {
        using var handshakeSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeSource.Token, softStop);
        handshakeSource.CancelAfter(_options.AuthenticationTimeout);
        var deadline = handshakeSource.Token;
        CancellationTokenSource? refusalSource = null;

        try
        {
            ProtocolFrame? frame;

            try
            {
                frame = await ReadFrameAsync(handshakeSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_lifetimeSource.IsCancellationRequested && !softStop.IsCancellationRequested)
            {
                // Authentication timeout: drop the unauthenticated connection.
                ReportHandshakeTimeout();
                return false;
            }

            if (frame is null)
            {
                _closeReason = GraphDatabaseEventSource.CloseReason.PeerClosed;
                return false; // The peer closed before starting up.
            }

            if (frame.Value.Type != ProtocolMessageType.Startup)
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.ProtocolViolation, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StartupExpected, frame.Value.Type), string.Empty, string.Empty).ConfigureAwait(false);
                return false;
            }

            if (!DatabaseWire.TryReadStartup(frame.Value.Payload.Span, out var startup, out var negotiated))
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.UnsupportedVersion, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ProtocolVersionUnsupported, startup.Version.Major, ProtocolVersion.Current), startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            SetNegotiatedVersion(negotiated);

            var state = _engine.State;
            if (state == EngineState.Disposed || state == EngineState.Faulted && _engine.HasEngineWideFailure)
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.Unavailable,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseServerEngineUnavailable, state),
                    startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            if (DatabaseFileNames.GetRefusalMessage(startup.Database) is { } refusal)
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.DatabaseNotFound, refusal, startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            GraphDatabase? database = null;
            DatabaseException? openFailure = null;
            try
            {
                database = await _server.Opens.OpenAsync(startup.Database, softStop).WaitAsync(deadline).ConfigureAwait(false);
            }
            catch (DatabaseNotFoundException)
            {
                // The engine has no database by that name.
            }
            catch (DatabaseException exception)
            {
                // Only an authenticated peer may learn why an existing database cannot open.
                openFailure = exception;
            }
            catch (OperationCanceledException) when (handshakeSource.IsCancellationRequested && !_lifetimeSource.IsCancellationRequested && !softStop.IsCancellationRequested)
            {
                // The open goes on without this login. Only an authenticated peer may learn that, so
                // the login gets the timeout once more, to authenticate.
                openFailure = DatabaseServerOpens<GraphDatabase>.CreateRefusal(startup.Database);
                refusalSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeSource.Token, softStop);
                refusalSource.CancelAfter(_options.AuthenticationTimeout);
                deadline = refusalSource.Token;
            }

            if (database is null && openFailure is null)
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.DatabaseNotFound, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseNotFound, startup.Database), startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            // Authenticate exchange. The MVP challenge carries no payload (trust
            // method); the client's response bytes are handed to the authenticator
            // as opaque evidence.
            await WriteFrameAsync(ProtocolMessageType.Authenticate, ReadOnlyMemory<byte>.Empty, deadline).ConfigureAwait(false);

            try
            {
                frame = await ReadFrameAsync(deadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_lifetimeSource.IsCancellationRequested && !softStop.IsCancellationRequested)
            {
                ReportHandshakeTimeout();
                return false;
            }

            if (frame is null)
            {
                _closeReason = GraphDatabaseEventSource.CloseReason.PeerClosed;
                return false;
            }

            if (frame.Value.Type != ProtocolMessageType.AuthenticateResponse)
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.ProtocolViolation, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.AuthenticationResponseExpected, frame.Value.Type), startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            ClaimsPrincipal? principal = await _authenticator.AuthenticateAsync(startup.Database, startup.Principal, frame.Value.Payload, deadline).ConfigureAwait(false);

            if (principal is null)
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.AuthenticationFailed, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.AuthenticationFailed, startup.Principal), startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            if (database is null)
            {
                await RefuseHandshakeAsync(openFailure!, startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            DatabaseRole role = database.Principals.FindRole(_authenticator, principal);
            if (role == DatabaseRole.None)
            {
                await RefuseCallerAsync(principal, startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            try
            {
                _databaseSession = await database.CreateSessionAsync(deadline).ConfigureAwait(false);
            }
            catch (DatabaseOfflineException exception)
            {
                // The database went offline after a failed durable flush (#1243): every session is
                // refused, with the coded reason, until it is reopened.
                await RefuseHandshakeAsync(exception, startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            SetAuthenticatedPrincipal(startup.Principal, principal, role);

            await WriteFrameAsync(ProtocolMessageType.Ready, _channel!.Negotiate(negotiated, startup.Capabilities).Encode(), deadline).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (handshakeSource.IsCancellationRequested && !_lifetimeSource.IsCancellationRequested && !softStop.IsCancellationRequested)
        {
            // The authentication timeout lapsed outside the two reads: while the database was
            // resolved or opened, a handshake frame was written, the authenticator ran, or the
            // session was created. The connection is dropped without an error frame, as at a
            // read, and the pump ends the session as it did when the cancellation reached it.
            ReportHandshakeTimeout();
            return false;
        }
        finally
        {
            refusalSource?.Dispose();
        }
    }

    private async Task ReadyLoopAsync(CancellationToken softStop)
    {
        var rowWriter = new DatabaseKeyWriter();

        while (true)
        {
            ProtocolFrame? frame;

            using (var idleSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeSource.Token, softStop))
            {
                idleSource.CancelAfter(_options.IdleTimeout);

                try
                {
                    frame = await ReadFrameAsync(idleSource.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (softStop.IsCancellationRequested && !_lifetimeSource.IsCancellationRequested)
                {
                    // Graceful drain: the session was idle at the frame boundary.
                    _closeReason = GraphDatabaseEventSource.CloseReason.Shutdown;
                    await TryWriteErrorAsync(ProtocolErrorCode.Unavailable, ErrorMessages.DatabaseServerSessionAbortFailure).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (!_lifetimeSource.IsCancellationRequested)
                {
                    // Idle timeout eviction.
                    _closeReason = GraphDatabaseEventSource.CloseReason.IdleTimeout;
                    await TryWriteErrorAsync(ProtocolErrorCode.Unavailable, ErrorMessages.ServerSessionReadyLoopAsyncValueTask).ConfigureAwait(false);
                    return;
                }
            }

            if (frame is null)
            {
                _closeReason = GraphDatabaseEventSource.CloseReason.PeerClosed;
                return; // The peer closed cleanly between frames.
            }

            switch (frame.Value.Type)
            {
                case (ProtocolMessageType)GraphProtocolMessageType.Execute:
                case (ProtocolMessageType)GraphProtocolMessageType.ExecutePaths:
                    // Executions run on the session lifetime token, not the soft-stop
                    // token: a drain lets in-flight statements finish.
                    await ExecuteAsync(frame.Value, rowWriter, _lifetimeSource.Token).ConfigureAwait(false);
                    var transaction = _databaseSession!.CurrentTransaction;
                    var status = transaction is null ? ProtocolTransactionStatus.Idle
                        : transaction.State == Assimalign.Cohesion.Database.Transactions.TransactionState.Faulted
                            ? ProtocolTransactionStatus.Failed : ProtocolTransactionStatus.Active;
                    await WriteFrameAsync(ProtocolMessageType.Ready,
                        new ProtocolTransactionStatusMessage(status, false).Encode(), _lifetimeSource.Token).ConfigureAwait(false);
                    break;

                case ProtocolMessageType.Ping:
                    await WriteFrameAsync(ProtocolMessageType.Pong, ReadOnlyMemory<byte>.Empty, _lifetimeSource.Token).ConfigureAwait(false);
                    break;

                case ProtocolMessageType.Terminate:
                    _closeReason = GraphDatabaseEventSource.CloseReason.Terminated;
                    return;

                default:
                    await RejectUnexpectedFrameAsync(frame.Value.Type).ConfigureAwait(false);
                    return;
            }
        }
    }

    private long RequestMemoryLimit => DatabaseRequestMemory.Limit(_engine.EngineOptions.QueryMemoryBudget);

    private async Task ExecuteAsync(ProtocolFrame frame, DatabaseKeyWriter rowWriter, CancellationToken cancellationToken)
    {
        // Values that need more memory than one statement may retain are left encoded.
        bool tooLarge = DatabaseRequestMemory.Exceeds(frame.Payload.Span, RequestMemoryLimit, GraphRequestMemory.Value);
        GraphProtocolExecuteMessage message = tooLarge
            ? GraphProtocolExecuteMessage.Create(DatabaseRequestMemory.ReadStatement(frame.Payload.Span))
            : GraphProtocolExecuteMessage.Decode(frame.Payload.Span);
        // Result-shape validation has no AST of its own; retain this exchange's complete text span.
        _statementLocation = Location.Create(1, 1 + message.Statement.Count(character => character == '\n'), 0, message.Statement.Length);
        Dictionary<string, object?>? parameters = null;
        bool invalidScalar = false;

        if (message.Parameters.Count > 0)
        {
            parameters = new Dictionary<string, object?>(message.Parameters.Count);

            foreach ((string name, byte[] encoded) in message.Parameters)
            {
                try
                {
                    parameters[name] = GraphCompositeEncoding.DecodeParameter(encoded, ref invalidScalar);
                }
                catch (DatabaseTypeException exception)
                {
                    // A malformed parameter component is a wire violation, not a
                    // statement failure.
                    throw new ProtocolException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ServerSessionExecuteAsyncProtocol, name), exception);
                }
            }
        }

        bool paths = frame.Type == (ProtocolMessageType)GraphProtocolMessageType.ExecutePaths;
        try
        {
            // Every request needs the owner: no statement says yet which lower role may send it.
            ThrowIfNotPermitted(DatabaseRole.Owner);
            if (string.IsNullOrWhiteSpace(message.Statement))
            {
                // The root never sees an empty wire statement either, so it is reported as a
                // parse failure, as the parse delegates below report theirs.
                var empty = new DatabaseParseException(ErrorMessages.SessionExecuteAsyncDatabaseParse, [new Diagnostic
                {
                    Code = "CG00001",
                    Message = ErrorMessages.SessionExecuteAsyncDatabaseParse,
                    Severity = DiagnosticSeverity.Error,
                    Location = DiagnosticLocation.Absolute,
                    Start = _statementLocation.Start,
                    End = _statementLocation.End,
                    Line = 1,
                }]);
                GraphDatabaseEventSource.Log.StatementParseFailed(this, _databaseSession!.Database.Name, empty);
                throw empty;
            }
            // The engine session parses and validates the statement, so a statement that fails
            // here aborts an explicit transaction exactly as one that fails in process (#1188).
            // Warnings precede scalar or path completion.
            // The parse delegates write StatementParseFailed for a statement that fails to parse:
            // it fails before the root session sees it, so the root's statement events do not.
            long executeStarted = Stopwatch.GetTimestamp();
            DatabaseResult result;
            try
            {
                result = await _databaseSession!.ExecuteStatementAsync(() =>
                {
                    if (tooLarge)
                    {
                        throw new GraphPlanningException("CG05020", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                            ErrorMessages.RequestMemoryExceeded, RequestMemoryLimit));
                    }
                    if (invalidScalar) { throw new GraphPlanningException("CG03003", ErrorMessages.PropertyKindUnsupported); }
                    return paths ? ParsePathsRequest(message.Statement, parameters) : ParseScalarRequest(message.Statement, parameters);
                }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (paths) { GraphDatabaseEventSource.Log.PathPhaseCompleted(Id, 0, executeStarted); }
            }
            try
            {
                BeforeResultWrite?.Invoke();
                if (paths)
                {
                    await WritePathsAsync(result, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await WriteResultAsync(result, rowWriter, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is DatabaseException or DatabaseTypeException
                || exception is ObjectDisposedException && !_transportDisposed)
            {
                // The client sees this statement fail, so it aborts an explicit transaction as an
                // execution failure does, although its operation already completed. Bolt marks the
                // transaction failed on any failure of the exchange, result streaming included.
                var reported = exception is ObjectDisposedException
                    ? _databaseSession!.Database.TranslateKernelFailure(exception) : exception;
                await _databaseSession!.AbortTransactionAsync(reported).ConfigureAwait(false);
                if (!ReferenceEquals(reported, exception)) { throw reported; }
                throw;
            }
        }
        catch (DatabaseParseException exception)
        {
            // Statement-level failures keep the session in the ready state.
            await WriteDiagnosticsAsync(DatabaseWire.PrepareDiagnostics(exception.Diagnostics), cancellationToken).ConfigureAwait(false);
            await WriteErrorAsync(ProtocolErrorCode.ParseFailure, DatabaseWire.ParseMessage(exception), cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (DatabaseOfflineException exception)
        {
            // The database is offline (#1243): every statement is refused, with the coded
            // reason, until it is reopened; the session stays ready to report it.
            await WriteDiagnosticsAsync(DatabaseWire.PrepareDiagnostics(exception.Diagnostics), cancellationToken).ConfigureAwait(false);
            await WriteErrorAsync(ProtocolErrorCode.Unavailable, exception.Message, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (DatabaseException exception)
        {
            var diagnostics = exception.Diagnostics;
            // The cause belongs to an earlier statement. Repeating its offsets would
            // point into the wrong query and sort it ahead of the transaction refusal.
            if (diagnostics is [{ Code: "CG04007" }] && exception.InnerException is DatabaseException cause)
            {
                diagnostics = [.. diagnostics, .. cause.Diagnostics.Select(item => new Diagnostic
                {
                    Code = item.Code,
                    Message = item.Message,
                    Severity = item.Severity,
                })];
            }
            await WriteDiagnosticsAsync(DatabaseWire.PrepareDiagnostics(diagnostics), cancellationToken).ConfigureAwait(false);
            await WriteErrorAsync(ProtocolErrorCode.ExecutionFailure, exception.Message, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (ObjectDisposedException exception) when (!_transportDisposed)
        {
            // Early session/database guards precede the engine's statement bracket. Preserve
            // their direct-API contract while answering a disposed wire statement with a code.
            var reported = (DatabaseException)_databaseSession!.Database.TranslateKernelFailure(exception);
            await WriteDiagnosticsAsync(DatabaseWire.PrepareDiagnostics(reported.Diagnostics), cancellationToken).ConfigureAwait(false);
            await WriteErrorAsync(ProtocolErrorCode.ExecutionFailure, reported.Message, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (DatabaseTypeException exception)
        {
            await WriteErrorAsync(ProtocolErrorCode.ExecutionFailure, exception.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    // The Execute exchange carries scalar, list and map columns, also with nodes, relationships and paths
    // inside a list or map. A column that is itself an entity or a path uses ExecutePaths.
    // A parse or validation failure is written and propagates unchanged. The filter takes the
    // failures ExecuteAsync answers as statement failures; anything else is an unexpected fault,
    // which the pump reports once, as SessionFaulted.
    private GraphQueryRequest ParseScalarRequest(string statement, IReadOnlyDictionary<string, object?>? parameters)
    {
        try
        {
            var shared = _databaseSession!.Database.ReadStatement(statement);
            return new GraphQueryRequest(shared.Syntax, parameters) { ScalarsOnly = true, Shared = shared };
        }
        catch (Exception exception) when (exception is DatabaseException or DatabaseTypeException)
        {
            GraphDatabaseEventSource.Log.StatementParseFailed(this, _databaseSession!.Database.Name, exception);
            throw;
        }
    }

    // The ExecutePaths exchange's parse delegate. A parse or validation failure is written and
    // propagates unchanged; the filter is ParseScalarRequest's.
    private GraphPathsQueryRequest ParsePathsRequest(string statement, IReadOnlyDictionary<string, object?>? parameters)
    {
        try
        {
            var shared = _databaseSession!.Database.ReadStatement(statement);
            return new GraphPathsQueryRequest(shared.Syntax, parameters) { Shared = shared };
        }
        catch (Exception exception) when (exception is DatabaseException or DatabaseTypeException)
        {
            GraphDatabaseEventSource.Log.StatementParseFailed(this, _databaseSession!.Database.Name, exception);
            throw;
        }
    }

    private async Task WritePathsAsync(DatabaseResult result, CancellationToken cancellationToken)
    {
        if (result is not GraphPathsQueryResult paths)
        {
            throw new GraphPlanningException("CG05001", ErrorMessages.SessionWritePathsAsyncGraphPlanning, _statementLocation);
        }
        byte[]? diagnosticPayload = DatabaseWire.PrepareDiagnostics(paths.Diagnostics);
        long batchStarted = Stopwatch.GetTimestamp();
        foreach (GraphPath path in paths.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long encodeStarted = Stopwatch.GetTimestamp();
            byte[]? payload = null;
            try
            {
                int length;
                try
                {
                    var message = new GraphProtocolPathMessage(path.Nodes, path.Relationships);
                    length = message.GetEncodedLength();
                    payload = ArrayPool<byte>.Shared.Rent(length);
                    length = message.Encode(payload.AsSpan(0, length));
                }
                finally { GraphDatabaseEventSource.Log.PathPhaseCompleted(Id, 1, encodeStarted); }
                long sendStarted = Stopwatch.GetTimestamp();
                try
                {
                    bool flush = Stopwatch.GetElapsedTime(batchStarted) >= TimeSpan.FromMilliseconds(10);
                    await WriteFrameAsync((ProtocolMessageType)GraphProtocolMessageType.Path,
                        payload.AsMemory(0, length), cancellationToken, flush).ConfigureAwait(false);
                    // Paths are already materialized: cooperative latency flushing adds no timer
                    // or competing writer. Count/byte bounds are enforced by the protocol writer.
                    if (flush)
                    {
                        batchStarted = Stopwatch.GetTimestamp();
                    }
                }
                finally { GraphDatabaseEventSource.Log.PathPhaseCompleted(Id, 2, sendStarted); }
            }
            finally
            {
                if (payload is not null) { ArrayPool<byte>.Shared.Return(payload, clearArray: true); }
            }
        }
        await WriteDiagnosticsAsync(diagnosticPayload, cancellationToken).ConfigureAwait(false);
        await WriteFrameAsync((ProtocolMessageType)GraphProtocolMessageType.PathsComplete,
            new GraphProtocolPathsCompleteMessage(paths.Paths.Count).Encode(), cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteResultAsync(DatabaseResult result, DatabaseKeyWriter rowWriter, CancellationToken cancellationToken)
    {
        byte[]? diagnosticPayload = DatabaseWire.PrepareDiagnostics(result.Diagnostics);
        if (result is DatabaseResultSet resultSet)
        {
            await using (resultSet.ConfigureAwait(false))
            {
                var columns = new List<(string Name, byte Type)>(resultSet.Columns.Count);

                foreach (DatabaseColumn column in resultSet.Columns)
                {
                    bool tagged = resultSet is GraphQueryResult graph && graph.CompositeColumns?[column.Ordinal] == true;
                    columns.Add((column.Name, (byte)((byte)column.Type | (tagged ? 0x80 : 0))));
                }

                using var encoder = new GraphResultRowEncoder(rowWriter, (resultSet as GraphQueryResult)?.CompositeColumns);
                byte[] header = new GraphProtocolResultHeaderMessage(columns).Encode();
                if (header.Length > GraphValueCodec.MaxPayloadLength) { throw new GraphPlanningException("CG02013", ErrorMessages.CompositeLimit); }
                await WriteFrameAsync((ProtocolMessageType)GraphProtocolMessageType.ResultHeader, header, cancellationToken).ConfigureAwait(false);
                await foreach (DatabaseRow row in resultSet.GetRowsAsync(cancellationToken).ConfigureAwait(false))
                {
                    await WriteFrameAsync((ProtocolMessageType)GraphProtocolMessageType.ResultRow, encoder.Encode(row), cancellationToken).ConfigureAwait(false);
                }

                await WriteDiagnosticsAsync(diagnosticPayload, cancellationToken).ConfigureAwait(false);
                await WriteFrameAsync((ProtocolMessageType)GraphProtocolMessageType.ResultComplete, new GraphProtocolResultCompleteMessage(resultSet.AffectedCount).Encode(), cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (result.Status != DatabaseResultStatus.Success)
        {
            var diagnostics = result.Diagnostics;
            string detail = diagnostics.FirstOrDefault(item => item.Severity == DiagnosticSeverity.Error)?.Message
                ?? diagnostics.FirstOrDefault()?.Message
                ?? string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ServerSessionWriteResultAsyncDatabase, result.Status);

            // Reported as an ExecutionFailure by the caller, which aborts an explicit transaction first.
            throw new DatabaseException(detail, diagnostics);
        }

        await WriteDiagnosticsAsync(diagnosticPayload, cancellationToken).ConfigureAwait(false);
        await WriteFrameAsync((ProtocolMessageType)GraphProtocolMessageType.ResultComplete, new GraphProtocolResultCompleteMessage(result.AffectedCount).Encode(), cancellationToken).ConfigureAwait(false);
    }

    private ValueTask WriteDiagnosticsAsync(byte[]? payload, CancellationToken cancellationToken)
        => payload is null ? ValueTask.CompletedTask : WriteFrameAsync(ProtocolMessageType.Diagnostics, payload, cancellationToken);

    private async ValueTask<ProtocolFrame?> ReadFrameAsync(CancellationToken cancellationToken)
    {
        try { return await _reader!.ReadFrameAsync(cancellationToken).ConfigureAwait(false); }
        catch (ObjectDisposedException)
        {
            _transportDisposed = true;
            throw;
        }
    }

    private async ValueTask WriteFrameAsync(ProtocolMessageType type, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken, bool flush = false)
    {
        try
        {
            BeforeTransportWrite?.Invoke();
            await _writer!.WriteFrameAsync(new ProtocolFrame(type, payload), cancellationToken).ConfigureAwait(false);
            if (flush || type != (ProtocolMessageType)GraphProtocolMessageType.Path)
            {
                BeforeTransportFlush?.Invoke();
                await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException)
        {
            // Only this transport boundary classifies a disposed writer as a session
            // failure. The execution handler must never try to write another frame to it.
            _transportDisposed = true;
            throw;
        }
    }

    private ValueTask WriteErrorAsync(ProtocolErrorCode code, string message, CancellationToken cancellationToken)
        => WriteFrameAsync(ProtocolMessageType.Error, DatabaseWire.EncodeError(code, message), cancellationToken);

    /// <summary>
    /// Best-effort error write for teardown paths where the peer may already be gone.
    /// </summary>
    private async ValueTask TryWriteErrorAsync(ProtocolErrorCode code, string message, byte[]? diagnostics = null)
    {
        try
        {
            // Start one budget before any terminal I/O. Aborting on cancellation also releases
            // transports whose write/flush ignores tokens or whose completion has no token.
            if (_terminalDrainSource is null)
            {
                _terminalDeadlineSource = new CancellationTokenSource();
                _terminalDrainSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeSource.Token, _terminalDeadlineSource.Token);
                _terminalDrainRegistration = _terminalDeadlineSource.Token.Register(static state => ((GraphDatabaseServerSession)state!).OnTerminalDrainDeadline(), this);
                _terminalDeadlineSource.CancelAfter(_options.ShutdownDrainTimeout);
            }
            if (diagnostics is not null)
            {
                await WriteFrameAsync(ProtocolMessageType.Diagnostics, diagnostics, _terminalDrainSource.Token).ConfigureAwait(false);
            }
            await WriteErrorAsync(code, message, _terminalDrainSource.Token).ConfigureAwait(false);
            _terminalResponseWritten = true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
    }

    /// <summary>
    /// Refuses the handshake: records why the session ends, writes the <c>HandshakeRefused</c>
    /// event, and sends the coded error frame (best effort).
    /// </summary>
    private ValueTask RefuseHandshakeAsync(ProtocolErrorCode code, string detail, string database, string principal)
    {
        _closeReason = GraphDatabaseEventSource.CloseReason.HandshakeRefused;
        GraphDatabaseEventSource.Log.HandshakeRefused(this, database, principal, code, detail);
        return TryWriteErrorAsync(code, detail);
    }

    /// <summary>
    /// Refuses the handshake of an authenticated peer because its database cannot be used. The event
    /// keeps the engine's whole message; the peer gets it without the details of the server's files.
    /// </summary>
    private ValueTask RefuseHandshakeAsync(DatabaseException refusal, string database, string principal)
    {
        _closeReason = GraphDatabaseEventSource.CloseReason.HandshakeRefused;
        GraphDatabaseEventSource.Log.HandshakeRefused(this, database, principal, ProtocolErrorCode.Unavailable, refusal.Message);
        string message = DatabaseWire.PrepareRefusal(refusal, database, out var diagnostics);
        return TryWriteErrorAsync(ProtocolErrorCode.Unavailable, message, diagnostics);
    }

    /// <summary>
    /// Refuses the handshake of an authenticated caller that no principal of the database stands
    /// for. The event also says which claims the caller has.
    /// </summary>
    private ValueTask RefuseCallerAsync(ClaimsPrincipal caller, string database, string principal)
    {
        _closeReason = GraphDatabaseEventSource.CloseReason.HandshakeRefused;
        string message = DatabaseWire.PrepareRefusal(caller, database, principal, out string detail, out byte[] diagnostics);
        GraphDatabaseEventSource.Log.HandshakeRefused(this, database, principal, ProtocolErrorCode.NotAuthorized, detail);
        return TryWriteErrorAsync(ProtocolErrorCode.NotAuthorized, message, diagnostics);
    }

    /// <summary>
    /// Records that the handshake outlived the authentication timeout, which drops the connection
    /// without an error frame.
    /// </summary>
    private void ReportHandshakeTimeout()
    {
        _closeReason = GraphDatabaseEventSource.CloseReason.HandshakeTimedOut;
        GraphDatabaseEventSource.Log.HandshakeTimedOut(this, _options.AuthenticationTimeout);
    }

    /// <summary>
    /// Terminates the session on a frame the ready state does not accept: records the violation
    /// and sends the error frame (best effort).
    /// </summary>
    private ValueTask RejectUnexpectedFrameAsync(ProtocolMessageType type)
    {
        string violation = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.RejectUnexpectedFrameAsyncValueTask, type);
        _closeReason = GraphDatabaseEventSource.CloseReason.ProtocolViolation;
        GraphDatabaseEventSource.Log.SessionProtocolViolation(this, violation);
        return TryWriteErrorAsync(ProtocolErrorCode.ProtocolViolation, violation);
    }

    /// <summary>
    /// Classifies a failure that reached the pump as the transport's, and names the close reason it
    /// gives the session; null for anything else, which stays a fault. The four model servers carry
    /// identical copies (plan D2). A reset reaches the pump as the TCP driver's raw
    /// <see cref="SocketException"/> or a <see cref="ConnectionException"/>, neither of which is an
    /// <see cref="IOException"/>; a stream that wraps one in an <see cref="IOException"/> is still
    /// the transport's. A bare <see cref="IOException"/> is not: it can be the storage device's.
    /// </summary>
    /// <param name="exception">What reached the pump.</param>
    /// <returns><c>ConnectionAborted</c>, <c>TransportFailed</c>, or null.</returns>
    // True when the transport's close, not the server's stop or abort, cancelled the pump.
    private bool ClosedUnderPump(CancellationToken softStop, CancellationToken hardAbort)
        => !softStop.IsCancellationRequested
            && !hardAbort.IsCancellationRequested
            && Volatile.Read(ref _abortRequested) == 0
            && _connection.ConnectionClosed.IsCancellationRequested;

    private static string? TransportCloseReason(Exception exception) => exception switch
    {
        ConnectionAbortedException => GraphDatabaseEventSource.CloseReason.ConnectionAborted,
        ConnectionException => GraphDatabaseEventSource.CloseReason.TransportFailed,
        SocketException => GraphDatabaseEventSource.CloseReason.TransportFailed,
        IOException { InnerException: SocketException or ConnectionException } => GraphDatabaseEventSource.CloseReason.TransportFailed,
        _ => null,
    };

    // Claim the same abort transition as hard stop. A deadline that loses that race
    // cannot report a second cause for an already aborted transport.
    private void OnTerminalDrainDeadline() => Abort(terminalDeadline: true);

    private async ValueTask DrainTerminalResponseAsync()
    {
        if (!_terminalResponseWritten) { return; }
        try
        {
            // Flush queues bytes in a transport pipe. Completing output lets its send pump
            // drain them before disposal can abort it. A peer that keeps its half open is
            // bounded by the deadline already running since before the terminal write. Keep
            // the abort registrations while joining completion: cancellation must abort the
            // transport, not abandon a pending operation that still owns its output.
            await _connection.Output.CompleteAsync().ConfigureAwait(false);
            // Output is complete. Bound the peer-close wait separately so an unread
            // pooled notice cannot hold StopAsync or a session slot for the outer budget.
            using var linger = CancellationTokenSource.CreateLinkedTokenSource(_terminalDrainSource!.Token);
            linger.CancelAfter(_options.TerminalDrainLinger);
            while (true)
            {
                var result = await _connection.Input.ReadAsync(linger.Token).ConfigureAwait(false);
                _connection.Input.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted || result.IsCanceled) { break; }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { /* Output completion can close a TLS reader. */ }
        catch (Exception exception) when (TransportCloseReason(exception) is not null)
        {
            // A terminal peer can reset or abort after consuming its error frame.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            GraphDatabaseEventSource.Log.SessionCleanupFailed(this, exception);
        }
    }

    private async ValueTask CleanupAsync()
    {
        try
        {
            // Teardown owns failures just like the pump. Attempt every release,
            // including the connection, when an earlier disposal fails.
            IAsyncDisposable?[] resources = [_databaseSession, _channel, _connection];
            foreach (var resource in resources)
            {
                if (resource is null) { continue; }
                try
                {
                    await resource.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // This session is terminal; remaining resources still need cleanup.
                    GraphDatabaseEventSource.Log.SessionCleanupFailed(this, exception);
                }
            }
        }
        finally
        {
            try
            {
                _lifetimeSource.Dispose();
                _server.OnSessionCompleted(this);
            }
            finally
            {
                _completion.SetResult();
            }
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Graph.Internal.GraphDatabaseServerSession _target;

        public DebugView(global::Assimalign.Cohesion.Database.Graph.Internal.GraphDatabaseServerSession value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Graph.GraphDatabaseSession? DatabaseSession => _target.DatabaseSession;
        public global::System.Guid Id => _target.Id;
    }
}
