using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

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
[global::System.Diagnostics.DebuggerDisplay("DocumentDatabaseServerSession Id={Id}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentDatabaseServerSession.DebugView))]
internal sealed class DocumentDatabaseServerSession : DatabaseServerSession
{
    private static readonly string _shutdownMessage = ErrorMessages.ServerShuttingDown;

    private readonly DocumentDatabaseServer _server;
    private readonly IDuplexConnection _connection;
    private readonly DocumentDatabaseServerOptions _options;
    private readonly DocumentDatabaseEngine _engine;
    private readonly DatabaseAuthenticator _authenticator;
    private readonly CancellationTokenSource _lifetimeSource;
    private readonly long _acceptedTimestamp;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ProtocolChannel? _channel;
    private ProtocolFrameReader? _reader;
    private ProtocolFrameWriter? _writer;
    private DocumentDatabaseSession? _databaseSession;
    private bool _terminalResponseWritten;
    private CancellationTokenSource? _terminalDrainSource;
    private CancellationTokenSource? _terminalDeadlineSource;
    private CancellationTokenRegistration _terminalDrainRegistration;
    private int _teardownClaimed;
    private string _closeReason = DocumentDatabaseEventSource.CloseReason.Unknown;

    // Set by Abort before it cancels the lifetime, so the pump can tell the server's own teardown
    // from a transport that closed under it.
    private int _abortRequested;

    internal DocumentDatabaseServerSession(
        DocumentDatabaseServer server,
        IDuplexConnection connection,
        DocumentDatabaseServerOptions options,
        DocumentDatabaseEngine engine,
        DatabaseAuthenticator authenticator)
    {
        _server = server;
        _connection = connection;
        _options = options;
        _engine = engine;
        _authenticator = authenticator;
        _lifetimeSource = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
        _acceptedTimestamp = DocumentDatabaseEventSource.Log.SessionTimestamp();
    }

    /// <inheritdoc />
    public override DocumentDatabaseSession? DatabaseSession => _databaseSession;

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
        // The drain deadline, connection close and hard abort can converge here. Claim abort
        // before cancelling the lifetime, whose linked terminal deadline calls back here too.
        if (Interlocked.Exchange(ref _abortRequested, 1) != 0) { return; }
        if (terminalDeadline)
        {
            DocumentDatabaseEventSource.Log.TerminalDrainTimedOut(this, _options.ShutdownDrainTimeout);
        }
        try
        {
            _lifetimeSource.Cancel();
            _connection.Abort(new ConnectionAbortedException(_shutdownMessage));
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
            abortRegistration = hardAbort.Register(static state => ((DocumentDatabaseServerSession)state!).Abort(), this);
            Stream stream = _connection.AsStream();
            _channel = new ProtocolChannel(stream, DocumentProtocol.Family, leaveOpen: true);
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
            _closeReason = DocumentDatabaseEventSource.CloseReason.ProtocolViolation;
            DocumentDatabaseEventSource.Log.SessionProtocolViolation(this, exception.Message);
            await TryWriteErrorAsync(ProtocolErrorCode.ProtocolViolation, exception.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ClosedUnderPump(softStop, hardAbort))
        {
            // The transport closed under a blocked read or write: a peer that reset or hung up. The
            // session's lifetime follows the connection's ConnectionClosed, which a duplex transport
            // signals as soon as it sees the close (#1459), so the in-flight operation ends in a
            // cancellation the server did not request. That is a transport outcome (plan D9).
            _closeReason = DocumentDatabaseEventSource.CloseReason.TransportFailed;
        }
        catch (OperationCanceledException) when (softStop.IsCancellationRequested && !_lifetimeSource.IsCancellationRequested && _databaseSession is not null)
        {
            // Ready can reach the peer before its explicit flush resumes. If soft stop
            // cancels that final handshake flush, the authenticated peer still needs its
            // terminal notice, just as one already inside the ready loop does.
            _closeReason = DocumentDatabaseEventSource.CloseReason.Shutdown;
            await TryWriteErrorAsync(ProtocolErrorCode.Unavailable, _shutdownMessage).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The server stopped or aborted the session mid-frame.
            _closeReason = DocumentDatabaseEventSource.CloseReason.Cancelled;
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
            _closeReason = DocumentDatabaseEventSource.CloseReason.Faulted;
            DocumentDatabaseEventSource.Log.SessionFaulted(this, exception);
            await TryWriteErrorAsync(ProtocolErrorCode.Internal, ErrorMessages.ServerSessionFaulted).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await DrainTerminalResponseAsync().ConfigureAwait(false);
                // A token-aware write can resume the pump inline while cancellation callbacks are
                // still running. Abort here too, before detaching a callback that has not run yet.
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
                frame = await _reader!.ReadFrameAsync(handshakeSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_lifetimeSource.IsCancellationRequested && !softStop.IsCancellationRequested)
            {
                // Authentication timeout: drop the unauthenticated connection.
                ReportHandshakeTimeout();
                return false;
            }

            if (frame is null)
            {
                _closeReason = DocumentDatabaseEventSource.CloseReason.PeerClosed;
                return false; // The peer closed before starting up.
            }

            if (frame.Value.Type != ProtocolMessageType.Startup)
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.ProtocolViolation, string.Format(ErrorMessages.StartupExpected, frame.Value.Type), string.Empty, string.Empty).ConfigureAwait(false);
                return false;
            }

            if (!DatabaseWire.TryReadStartup(frame.Value.Payload.Span, out var startup, out var negotiated))
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.UnsupportedVersion, string.Format(ErrorMessages.ProtocolVersionUnsupported, startup.Version.Major, ProtocolVersion.Current), startup.Database, startup.Principal).ConfigureAwait(false);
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

            DocumentDatabase? database = null;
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
                openFailure = DatabaseServerOpens<DocumentDatabase>.CreateRefusal(startup.Database);
                refusalSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeSource.Token, softStop);
                refusalSource.CancelAfter(_options.AuthenticationTimeout);
                deadline = refusalSource.Token;
            }

            if (database is null && openFailure is null)
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.DatabaseNotFound, string.Format(ErrorMessages.DatabaseNotFound, startup.Database), startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            // Authenticate exchange. The MVP challenge carries no payload (trust
            // method); the client's response bytes are handed to the authenticator
            // as opaque evidence.
            await WriteFrameAsync(ProtocolMessageType.Authenticate, ReadOnlyMemory<byte>.Empty, deadline).ConfigureAwait(false);

            try
            {
                frame = await _reader.ReadFrameAsync(deadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_lifetimeSource.IsCancellationRequested && !softStop.IsCancellationRequested)
            {
                ReportHandshakeTimeout();
                return false;
            }

            if (frame is null)
            {
                _closeReason = DocumentDatabaseEventSource.CloseReason.PeerClosed;
                return false;
            }

            if (frame.Value.Type != ProtocolMessageType.AuthenticateResponse)
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.ProtocolViolation, string.Format(ErrorMessages.AuthenticationResponseExpected, frame.Value.Type), startup.Database, startup.Principal).ConfigureAwait(false);
                return false;
            }

            ClaimsPrincipal? principal = await _authenticator.AuthenticateAsync(startup.Database, startup.Principal, frame.Value.Payload, deadline).ConfigureAwait(false);

            if (principal is null)
            {
                await RefuseHandshakeAsync(ProtocolErrorCode.AuthenticationFailed, string.Format(ErrorMessages.AuthenticationFailed, startup.Principal), startup.Database, startup.Principal).ConfigureAwait(false);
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

        while (true)
        {
            ProtocolFrame? frame;

            using (var idleSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeSource.Token, softStop))
            {
                idleSource.CancelAfter(_options.IdleTimeout);

                try
                {
                    frame = await _reader!.ReadFrameAsync(idleSource.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (softStop.IsCancellationRequested && !_lifetimeSource.IsCancellationRequested)
                {
                    // Graceful drain: the session was idle at the frame boundary.
                    _closeReason = DocumentDatabaseEventSource.CloseReason.Shutdown;
                    await TryWriteErrorAsync(ProtocolErrorCode.Unavailable, _shutdownMessage).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (!_lifetimeSource.IsCancellationRequested)
                {
                    // Idle timeout eviction.
                    _closeReason = DocumentDatabaseEventSource.CloseReason.IdleTimeout;
                    await TryWriteErrorAsync(ProtocolErrorCode.Unavailable, ErrorMessages.IdleTimeoutExceeded).ConfigureAwait(false);
                    return;
                }
            }

            if (frame is null)
            {
                _closeReason = DocumentDatabaseEventSource.CloseReason.PeerClosed;
                return; // The peer closed cleanly between frames.
            }

            switch (frame.Value.Type)
            {
                case (ProtocolMessageType)DocumentProtocolMessageType.Execute:
                case (ProtocolMessageType)DocumentProtocolMessageType.Command:
                    // Executions run on the session lifetime token, not the soft-stop
                    // token: a drain lets in-flight statements finish.
                    await ExecuteAsync(frame.Value, _lifetimeSource.Token).ConfigureAwait(false);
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
                    _closeReason = DocumentDatabaseEventSource.CloseReason.Terminated;
                    return;

                default:
                    await RejectUnexpectedFrameAsync(frame.Value.Type).ConfigureAwait(false);
                    return;
            }
        }
    }

    private async Task ExecuteAsync(ProtocolFrame frame, CancellationToken cancellationToken)
    {
        DocumentProtocolExecuteMessage? execute = frame.Type == (ProtocolMessageType)DocumentProtocolMessageType.Execute
            ? DocumentProtocolExecuteMessage.Decode(frame.Payload.Span) : null;
        try
        {
            // Every request needs the owner: no statement or command says yet which lower role may
            // send it.
            ThrowIfNotPermitted(DatabaseRole.Owner);
            if (execute is not null)
            {
                ThrowIfTooLarge(DocumentRequestMemory.Parameters, execute.Parameters.Span);
                var shared = _databaseSession!.Database.ReadStatement(execute.Statement);
                var statement = shared.Syntax;
                using var parametersJson = JsonDocument.Parse(execute.Parameters, new JsonDocumentOptions { MaxDepth = 256 });
                var result = await _databaseSession!.ExecuteStatementAsync(() =>
                {
                    var diagnostics = statement.Diagnostics.ToArray();
                    if (string.IsNullOrWhiteSpace(execute.Statement) || diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
                    {
                        string detail = string.Join("; ", diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Message));
                        var error = new DatabaseParseException(detail.Length == 0 ? ErrorMessages.StatementInvalid : detail, diagnostics);
                        DocumentDatabaseEventSource.Log.StatementParseFailed(this, _databaseSession!.Database.Name, error);
                        throw error;
                    }
                    // Controls ignore supplied parameters. Ordinary parameter validation belongs
                    // inside statement admission so a failure also faults an explicit transaction.
                    var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
                    if (statement.OqlExpression is not OqlTransactionExpression)
                    {
                        foreach (var property in parametersJson.RootElement.EnumerateObject())
                        {
                            if (!parameters.TryAdd(property.Name, property.Value.Clone()))
                            {
                                throw DatabaseException.CreateDocumentsFailure("CD01009", ErrorMessages.ParameterNameDuplicate);
                            }
                        }
                    }
                    return new DocumentQueryRequest(shared, parameters);
                }, cancellationToken).ConfigureAwait(false);
                await WriteResultAsync(result, cancellationToken, statement.OqlExpression.Location).ConfigureAwait(false);
            }
            else
            {
                DocumentProtocolCommandMessage command;
                try
                {
                    command = DocumentProtocolCommandMessage.Decode(frame.Payload.Span);
                }
                catch (ProtocolException error) when (error.InnerException is JsonException ||
                    error.InnerException is DecoderFallbackException && HasValidPutIdentifiers(frame.Payload.Span))
                {
                    throw DatabaseException.InvalidDocumentContent(error.InnerException);
                }
                await RunCommandAsync(command, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is DatabaseException or DatabaseTypeException or JsonException)
        {
            // Preflight and response encoding can fail outside an engine operation. Abort active
            // explicit work before reporting Failure; an already faulted or ended transaction
            // keeps its original cause/outcome. The single pump owns this session access.
            await _databaseSession!.AbortTransactionAsync(exception).ConfigureAwait(false);
            ProtocolErrorCode code = exception is DatabaseParseException ? ProtocolErrorCode.ParseFailure :
                exception is DatabaseOfflineException ? ProtocolErrorCode.Unavailable : ProtocolErrorCode.ExecutionFailure;
            IReadOnlyList<Diagnostic> diagnostics = exception is DatabaseException databaseException ? databaseException.Diagnostics : [];
            await WriteFrameAsync((ProtocolMessageType)DocumentProtocolMessageType.Failure,
                CreateFailure(code, exception.Message, diagnostics).Encode(), cancellationToken).ConfigureAwait(false);
            return;
        }
    }

    // The JSON is still text here. Its elements are counted before any of them is built.
    private void ThrowIfTooLarge(Func<ReadOnlySpan<byte>, long> measure, ReadOnlySpan<byte> json)
    {
        long limit = DatabaseRequestMemory.Limit(_engine.EngineOptions.StatementMemoryBudget);
        if (DatabaseRequestMemory.MayExceed(json.Length, limit) && measure(json) > limit)
        {
            throw new DocumentPlanningException("CD05018", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.RequestMemoryExceeded, limit));
        }
    }

    // The decoder wraps invalid UTF-8 in identifiers and content alike. Only the latter
    // occurs after it has verified the complete PUT envelope.
    private static bool HasValidPutIdentifiers(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || payload[0] != (byte)DocumentProtocolOperation.Put) { return false; }
        int position = 1;
        try
        {
            _ = ProtocolPayload.ReadString(payload, ref position); // Collection
            _ = ProtocolPayload.ReadString(payload, ref position); // Document ID
            return true;
        }
        catch (ProtocolException) { return false; }
    }

    private static DocumentProtocolFailureMessage CreateFailure(ProtocolErrorCode code, string message, IReadOnlyList<Diagnostic> diagnostics)
    {
        // A rejected identifier can fill the request frame; repeating it in an error would exceed
        // the response limit. Bound text and diagnostic cardinality before encoding. Even worst-case
        // UTF-8 expansion stays below 5 MiB, preserving a terminal, reusable response.
        const int maximumDiagnostics = 256;
        var bounded = diagnostics.Take(maximumDiagnostics).Select(diagnostic => new Diagnostic
        {
            Code = diagnostic.Code is null ? null : DatabaseWire.BoundFailureText(diagnostic.Code, 256),
            Message = diagnostic.Message is null ? null : DatabaseWire.BoundFailureText(diagnostic.Message),
            Start = diagnostic.Start, End = diagnostic.End, Line = diagnostic.Line,
            Severity = diagnostic.Severity, Location = diagnostic.Location,
        }).ToArray();
        message = DatabaseWire.BoundFailureText(message);
        if (diagnostics.Count > maximumDiagnostics) { message += ErrorMessages.DiagnosticsOmitted; }
        return new(code, message, bounded);
    }

    private async Task WriteResultAsync(DatabaseResult result, CancellationToken cancellationToken, Location? location = null)
    {
        if (result is DatabasePlanDescription description)
        {
            await WriteDescriptionAsync(description, cancellationToken).ConfigureAwait(false);
            return;
        }
        long count = 0;
        if (result is DatabaseResultSet set)
        {
            await using (set.ConfigureAwait(false))
            {
                bool wholeDocuments = set is DocumentQueryResult { BareValue: true };
                using var json = new DocumentRowWriter();
                await WriteResultFrameAsync(DocumentProtocolMessageType.ResultHeader,
                    new DocumentProtocolResultHeaderMessage(set.Columns.Select(column => (column.Name, (byte)column.Type)).ToArray(), wholeDocuments).Encode(), cancellationToken).ConfigureAwait(false);
                await foreach (DatabaseRow row in set.GetRowsAsync(cancellationToken).ConfigureAwait(false))
                {
                    await WriteResultFrameAsync(DocumentProtocolMessageType.Document,
                        json.Write(row, set.Columns, wholeDocuments, location),
                        cancellationToken).ConfigureAwait(false);
                    count++;
                }
            }
        }
        else if (result.Status != DatabaseResultStatus.Success)
        {
            throw new DatabaseException(ErrorMessages.StatementFailed, result.Diagnostics);
        }
        await WriteResultFrameAsync(DocumentProtocolMessageType.Complete, new DocumentProtocolCompleteMessage(count, result.AffectedCount).Encode(), cancellationToken).ConfigureAwait(false);
    }

    private async Task RunCommandAsync(DocumentProtocolCommandMessage command, CancellationToken cancellationToken)
    {
        var session = _databaseSession!;
        session.ThrowIfCommandRefuses();
        if (command.Operation != DocumentProtocolOperation.ListCollections && string.IsNullOrWhiteSpace(command.Collection))
        {
            throw new DocumentPlanningException("CD05001", ErrorMessages.CollectionNameMissing);
        }
        long count = 0;
        long affected = -1;
        switch (command.Operation)
        {
            case DocumentProtocolOperation.Get:
            case DocumentProtocolOperation.Put:
            case DocumentProtocolOperation.Delete:
                if (command.Operation == DocumentProtocolOperation.Put)
                {
                    ThrowIfTooLarge(DocumentRequestMemory.Content, command.Content.Span);
                    // A response too large for the frame must never be discovered after a write.
                    _ = ResultFrame(DocumentProtocolMessageType.StoredDocument,
                        new DocumentProtocolStoredDocumentMessage(new Document(command.Id, new DocumentVersion(0), command.Content)).Encode());
                }
                var collection = await session.GetCollectionAsync(command.Collection, cancellationToken).ConfigureAwait(false);
                Document? document;
                if (command.Operation == DocumentProtocolOperation.Get)
                {
                    document = await collection.GetAsync(session, command.Id, cancellationToken).ConfigureAwait(false);
                }
                else if (command.Operation == DocumentProtocolOperation.Put)
                {
                    document = await collection.PutAsync(session, command.Id, command.Content, command.ExpectedVersion, cancellationToken).ConfigureAwait(false);
                    affected = 1;
                }
                else
                {
                    affected = await collection.DeleteAsync(session, command.Id, command.ExpectedVersion, cancellationToken).ConfigureAwait(false) ? 1 : 0;
                    document = null;
                }
                if (document is { } stored)
                {
                    await WriteResultFrameAsync(DocumentProtocolMessageType.StoredDocument, new DocumentProtocolStoredDocumentMessage(stored).Encode(), cancellationToken).ConfigureAwait(false);
                    count++;
                }
                break;
            case DocumentProtocolOperation.CreateCollection:
                var created = await session.CreateCollectionAsync(command.Collection, cancellationToken).ConfigureAwait(false);
                await WriteResultFrameAsync(DocumentProtocolMessageType.Collection, new DocumentProtocolCollectionMessage(created.Name).Encode(), cancellationToken).ConfigureAwait(false);
                count++;
                affected = 0;
                break;
            case DocumentProtocolOperation.GetCollection:
                var found = await session.GetCollectionAsync(command.Collection, cancellationToken).ConfigureAwait(false);
                await WriteResultFrameAsync(DocumentProtocolMessageType.Collection, new DocumentProtocolCollectionMessage(found.Name).Encode(), cancellationToken).ConfigureAwait(false);
                count++;
                break;
            case DocumentProtocolOperation.DropCollection:
                await session.DropCollectionAsync(command.Collection, cancellationToken).ConfigureAwait(false);
                affected = 0;
                break;
            case DocumentProtocolOperation.ListCollections:
                await foreach (var item in session.GetCollectionsAsync(cancellationToken).ConfigureAwait(false))
                {
                    await WriteResultFrameAsync(DocumentProtocolMessageType.Collection, new DocumentProtocolCollectionMessage(item.Name).Encode(), cancellationToken).ConfigureAwait(false);
                    count++;
                }
                break;
        }
        await WriteResultFrameAsync(DocumentProtocolMessageType.Complete, new DocumentProtocolCompleteMessage(count, affected).Encode(), cancellationToken).ConfigureAwait(false);
    }

    // Documents' wire carries each description row as a JSON document whose members are the
    // shared columns. It uses the existing document stream, with no new protocol messages.
    private async Task WriteDescriptionAsync(DatabasePlanDescription description, CancellationToken cancellationToken)
    {
        await using (description.ConfigureAwait(false))
        {
            await WriteResultFrameAsync(DocumentProtocolMessageType.ResultHeader,
                new DocumentProtocolResultHeaderMessage([("document", (byte)DatabaseType.Json)], true).Encode(), cancellationToken).ConfigureAwait(false);
            long count = 0;
            using var writer = new DocumentRowWriter();
            await foreach (var row in description.GetRowsAsync(cancellationToken).ConfigureAwait(false))
            {
                await WriteResultFrameAsync(DocumentProtocolMessageType.Document,
                    new DocumentProtocolResultMessage(writer.Write(row, description.Columns, bareValue: false)).Encode(), cancellationToken).ConfigureAwait(false);
                count++;
            }
            await WriteResultFrameAsync(DocumentProtocolMessageType.Complete,
                new DocumentProtocolCompleteMessage(count, description.AffectedCount).Encode(), cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask WriteResultFrameAsync(DocumentProtocolMessageType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var frame = ResultFrame(type, payload);
        await WriteFrameAsync(frame.Type, frame.Payload, cancellationToken).ConfigureAwait(false);
    }

    private static ProtocolFrame ResultFrame(DocumentProtocolMessageType type, ReadOnlyMemory<byte> payload)
    {
        if ((uint)payload.Length > ProtocolFrameHeader.MaxPayloadLength)
        {
            throw DatabaseException.CreateDocumentsFailure("CD05016", ErrorMessages.ResultTooLarge);
        }
        return new ProtocolFrame((ProtocolMessageType)type, payload);
    }


    private async ValueTask WriteFrameAsync(ProtocolMessageType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await _writer!.WriteFrameAsync(new ProtocolFrame(type, payload), cancellationToken).ConfigureAwait(false);
        await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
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
                _terminalDrainRegistration = _terminalDeadlineSource.Token.Register(static state => ((DocumentDatabaseServerSession)state!).OnTerminalDrainDeadline(), this);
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
        _closeReason = DocumentDatabaseEventSource.CloseReason.HandshakeRefused;
        DocumentDatabaseEventSource.Log.HandshakeRefused(this, database, principal, code, detail);
        return TryWriteErrorAsync(code, detail);
    }

    /// <summary>
    /// Refuses the handshake of an authenticated peer because its database cannot be used. The event
    /// keeps the engine's whole message; the peer gets it without the details of the server's files.
    /// </summary>
    private ValueTask RefuseHandshakeAsync(DatabaseException refusal, string database, string principal)
    {
        _closeReason = DocumentDatabaseEventSource.CloseReason.HandshakeRefused;
        DocumentDatabaseEventSource.Log.HandshakeRefused(this, database, principal, ProtocolErrorCode.Unavailable, refusal.Message);
        string message = DatabaseWire.PrepareRefusal(refusal, database, out var diagnostics);
        return TryWriteErrorAsync(ProtocolErrorCode.Unavailable, message, diagnostics);
    }

    /// <summary>
    /// Refuses the handshake of an authenticated caller that no principal of the database stands
    /// for. The event also says which claims the caller has.
    /// </summary>
    private ValueTask RefuseCallerAsync(ClaimsPrincipal caller, string database, string principal)
    {
        _closeReason = DocumentDatabaseEventSource.CloseReason.HandshakeRefused;
        string message = DatabaseWire.PrepareRefusal(caller, database, principal, out string detail, out byte[] diagnostics);
        DocumentDatabaseEventSource.Log.HandshakeRefused(this, database, principal, ProtocolErrorCode.NotAuthorized, detail);
        return TryWriteErrorAsync(ProtocolErrorCode.NotAuthorized, message, diagnostics);
    }

    /// <summary>
    /// Records that the handshake outlived the authentication timeout, which drops the connection
    /// without an error frame.
    /// </summary>
    private void ReportHandshakeTimeout()
    {
        _closeReason = DocumentDatabaseEventSource.CloseReason.HandshakeTimedOut;
        DocumentDatabaseEventSource.Log.HandshakeTimedOut(this, _options.AuthenticationTimeout);
    }

    /// <summary>
    /// Terminates the session on a frame the ready state does not accept: records the violation
    /// and sends the error frame (best effort).
    /// </summary>
    private ValueTask RejectUnexpectedFrameAsync(ProtocolMessageType type)
    {
        string violation = string.Format(ErrorMessages.ReadyFrameUnexpected, type);
        _closeReason = DocumentDatabaseEventSource.CloseReason.ProtocolViolation;
        DocumentDatabaseEventSource.Log.SessionProtocolViolation(this, violation);
        return TryWriteErrorAsync(ProtocolErrorCode.ProtocolViolation, violation);
    }

    /// <summary>
    /// Classifies a failure that reached the pump as the transport's, and names the close reason it
    /// gives the session; null for anything else, which stays a fault. The five model servers carry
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
        ConnectionAbortedException => DocumentDatabaseEventSource.CloseReason.ConnectionAborted,
        ConnectionException => DocumentDatabaseEventSource.CloseReason.TransportFailed,
        SocketException => DocumentDatabaseEventSource.CloseReason.TransportFailed,
        IOException { InnerException: SocketException or ConnectionException } => DocumentDatabaseEventSource.CloseReason.TransportFailed,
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
            DocumentDatabaseEventSource.Log.SessionCleanupFailed(this, exception);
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
                    DocumentDatabaseEventSource.Log.SessionCleanupFailed(this, exception);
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
        private readonly global::Assimalign.Cohesion.Database.Documents.Internal.DocumentDatabaseServerSession _target;

        public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentDatabaseServerSession value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Documents.DocumentDatabaseSession? DatabaseSession => _target.DatabaseSession;
        public global::System.Guid Id => _target.Id;
    }
}
