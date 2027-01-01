using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;

// Deviates from the namespace-matches-assembly rule: shared engine code retains its owning namespace.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// The handshake, idle read deadline and output buffering of a server session.
/// Each model owns its request loop, response boundaries and events.
/// </summary>
/// <remarks>
/// The handshake is a chain of steps. A step that ends the handshake has told the peer and the log
/// why, and the later ones do not run. Before <see cref="AuthenticateAsync"/> has succeeded, a peer
/// learns of a database only whether it exists, and with a password whether it is open. Only
/// <see cref="AdmitAsync"/> decides what an authenticated caller gets.
/// </remarks>
/// <typeparam name="TDatabase">The model's database type.</typeparam>
internal abstract class DatabaseModelServerSession<TDatabase> : DatabaseServerSession
    where TDatabase : DatabaseInstance
{
    private readonly DatabaseEngine _engine;
    private readonly DatabaseServerOpens<TDatabase> _opens;
    private readonly DatabaseLoginPolicy _policy;
    private readonly TimeSpan _authenticationTimeout;
    private DatabasePrincipalStore.Snapshot? _checked;
    private DatabasePrincipal? _passwordPrincipal;

    protected DatabaseModelServerSession(
        DatabaseEngine engine,
        DatabaseServerOpens<TDatabase> opens,
        DatabaseLoginPolicy policy,
        TimeSpan authenticationTimeout)
    {
        _engine = engine;
        _opens = opens;
        _policy = policy;
        _authenticationTimeout = authenticationTimeout;
    }

    /// <summary>
    /// Runs the handshake under the authentication timeout.
    /// </summary>
    /// <param name="channel">The channel of the connection, which agrees on the capabilities.</param>
    /// <param name="lifetime">Canceled when the session or its connection ends.</param>
    /// <param name="softStop">Canceled when the server begins to stop.</param>
    /// <returns>True when the session is ready for requests, or false when the handshake ended it.</returns>
    protected async Task<bool> HandshakeAsync(ProtocolChannel channel, CancellationToken lifetime, CancellationToken softStop)
    {
        Writer = channel.Writer;
        using var login = new Login(_authenticationTimeout, lifetime, softStop);
        try
        {
            return await ReceiveStartupAsync(login).ConfigureAwait(false)
                && await OpenDatabaseAsync(login).ConfigureAwait(false)
                && await AuthenticateAsync(login).ConfigureAwait(false)
                && await AdmitAsync(login, channel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (login.IsLate)
        {
            // The authentication timeout passed outside a read: while a frame was written, the
            // authenticator ran or the session was created. The connection is dropped without an
            // error frame, as at a read.
            ReportHandshakeTimedOut();
            return false;
        }
    }

    /// <summary>
    /// Reads the next frame of the connection.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The frame, or null when the peer has closed the connection.</returns>
    protected abstract ValueTask<ProtocolFrame?> ReadFrameAsync(CancellationToken cancellationToken);

    // One linked source per ready loop. A synchronously buffered frame never
    // arms a timer. The deadline covers the whole pending frame, including a
    // partial payload, and is disarmed before the statement can start.
    protected sealed class ReadyReader : IDisposable
    {
        private readonly DatabaseModelServerSession<TDatabase> _session;
        private readonly CancellationToken _lifetime;
        private readonly CancellationToken _softStop;
        private readonly TimeSpan _timeout;
        private CancellationTokenSource _idle;

        internal ReadyReader(DatabaseModelServerSession<TDatabase> session, CancellationToken lifetime,
            CancellationToken softStop, TimeSpan timeout)
        {
            _session = session;
            _lifetime = lifetime;
            _softStop = softStop;
            _timeout = timeout;
            _idle = CancellationTokenSource.CreateLinkedTokenSource(lifetime, softStop);
        }

        internal ValueTask<ProtocolFrame?> ReadAsync()
        {
            var read = _session.ReadFrameAsync(_idle.Token);
            if (read.IsCompleted) { return read; }
            _idle.CancelAfter(_timeout);
            return WaitAsync(read);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<ProtocolFrame?> WaitAsync(ValueTask<ProtocolFrame?> read)
        {
            var frame = await read.ConfigureAwait(false);
            if (!_idle.TryReset())
            {
                // The frame won a race with cancellation. Preserve a stop or
                // abort on the next read, and leave the elapsed timer behind.
                _idle.Dispose();
                _idle = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, _softStop);
            }
            return frame;
        }

        public void Dispose() => _idle.Dispose();
    }

    internal ProtocolFrameWriter Writer { get; set; } = null!;

    // A failed send stays a transport failure if unwinding also fails in the
    // row source. In particular Graph distinguishes a disposed transport from
    // a disposed engine object.
    protected bool TransportFailed { get; set; }

    // Per-session test seams for delivery failures and slow result sources.
    internal Action? BeforeTransportWrite { get; set; }
    internal Action? BeforeTransportFlush { get; set; }
    internal Func<IAsyncEnumerable<DatabaseRow>, IAsyncEnumerable<DatabaseRow>>? RowsOverride { get; set; }

    // Send by default. Only a model's result frames may wait for an explicit
    // boundary, such as Ready or OperationComplete.
    protected async ValueTask WriteFrameAsync(ProtocolMessageType type, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken, bool flush = true)
    {
        try
        {
            BeforeTransportWrite?.Invoke();
            await Writer.WriteFrameAsync(new ProtocolFrame(type, payload), cancellationToken).ConfigureAwait(false);
            if (flush) { await FlushAsync(cancellationToken).ConfigureAwait(false); }
        }
        catch
        {
            TransportFailed = true;
            throw;
        }
    }

    private ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        BeforeTransportFlush?.Invoke();
        return Writer.FlushAsync(cancellationToken);
    }

    protected IAsyncEnumerator<DatabaseRow> GetRows(DatabaseResultSet result, CancellationToken cancellationToken)
    {
        var rows = result.GetRowsAsync(cancellationToken);
        return (RowsOverride?.Invoke(rows) ?? rows).GetAsyncEnumerator();
    }

    protected ValueTask<bool> MoveNextAsync<T>(IAsyncEnumerator<T> rows, CancellationToken cancellationToken)
    {
        var move = rows.MoveNextAsync();
        return move.IsCompleted ? move : FlushAndWaitAsync(move, cancellationToken);
    }

    private async ValueTask<bool> FlushAndWaitAsync(ValueTask<bool> move, CancellationToken cancellationToken)
    {
        try
        {
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TransportFailed = true;
            // Even a failed send must join the move before the caller disposes
            // the enumerator. Preserve the initiating transport failure.
            try { await move.ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
            throw;
        }
        return await move.ConfigureAwait(false);
    }

    /// <summary>
    /// Sends the last frames of a session, if the peer still takes them.
    /// </summary>
    /// <param name="code">The error code.</param>
    /// <param name="message">The error message.</param>
    /// <param name="diagnostics">The payload of the diagnostics frame before the error, or null for none.</param>
    /// <returns>A task that never fails.</returns>
    protected abstract ValueTask TryWriteErrorAsync(ProtocolErrorCode code, string message, byte[]? diagnostics = null);

    /// <summary>
    /// Gets the principals of a database.
    /// </summary>
    /// <param name="database">The database.</param>
    /// <returns>The stored principals.</returns>
    protected abstract DatabasePrincipalStore GetPrincipals(TDatabase database);

    /// <summary>
    /// Creates the engine session of this server session and keeps it.
    /// </summary>
    /// <param name="database">The database of the login.</param>
    /// <param name="cancellationToken">Cancels the creation.</param>
    /// <returns>A task that ends when the engine session exists.</returns>
    protected abstract ValueTask CreateDatabaseSessionAsync(TDatabase database, CancellationToken cancellationToken);

    /// <summary>
    /// Records that the peer closed the connection during the handshake.
    /// </summary>
    protected abstract void ReportPeerClosed();

    /// <summary>
    /// Records that the handshake outlived the authentication timeout.
    /// </summary>
    protected abstract void ReportHandshakeTimedOut();

    /// <summary>
    /// Records that the handshake was refused.
    /// </summary>
    /// <param name="database">The name of the database that the client asked for.</param>
    /// <param name="principal">The name that the client gave itself.</param>
    /// <param name="code">The error code that the peer gets.</param>
    /// <param name="detail">The reason with everything that only the server's log may show.</param>
    protected abstract void ReportHandshakeRefused(string database, string principal, ProtocolErrorCode code, string detail);

    /// <summary>
    /// Records, before the refusal of the handshake, that the engine serves no database.
    /// </summary>
    /// <param name="state">The state of the engine.</param>
    protected virtual void ReportEngineRefused(EngineState state)
    {
    }

    /// <summary>
    /// Finds out whether an open database is refused all the same, because the engine fails on it.
    /// </summary>
    /// <param name="database">The database of an authenticated caller that has a role in it.</param>
    /// <returns>The code and the message of the refusal, or null for a database that is served.</returns>
    protected virtual (string Code, string Message)? FindRefusal(TDatabase database) => null;

    private async Task<bool> ReceiveStartupAsync(Login login)
    {
        if (await ReceiveAsync(login).ConfigureAwait(false) is not { } frame) { return false; }

        if (frame.Type != ProtocolMessageType.Startup)
        {
            return await RefuseAsync(login, ProtocolErrorCode.ProtocolViolation,
                string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.StartupExpected, frame.Type)).ConfigureAwait(false);
        }

        bool supported = DatabaseWire.TryReadStartup(frame.Payload.Span, out var startup, out var version);
        login.Startup = startup;
        if (!supported)
        {
            return await RefuseAsync(login, ProtocolErrorCode.UnsupportedVersion,
                string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.ProtocolVersionUnsupported, startup.Version.Major, ProtocolVersion.Current)).ConfigureAwait(false);
        }

        login.Version = version;
        SetNegotiatedVersion(version);
        return true;
    }

    // A database that exists and cannot be used does not end the handshake here: the peer is not
    // authenticated yet. AdmitAsync tells it.
    private async Task<bool> OpenDatabaseAsync(Login login)
    {
        // A failure of one database is refused with that database and not for the whole engine.
        var state = _engine.State;
        if (state == EngineState.Disposed || state == EngineState.Faulted && _engine.HasEngineWideFailure)
        {
            ReportEngineRefused(state);
            return await RefuseAsync(login, ProtocolErrorCode.Unavailable,
                string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.EngineUnavailable, state)).ConfigureAwait(false);
        }

        string name = login.Startup.Database;
        if (DatabaseFileNames.GetRefusalMessage(name) is { } refusal)
        {
            return await RefuseAsync(login, ProtocolErrorCode.DatabaseNotFound, refusal).ConfigureAwait(false);
        }

        try
        {
            login.Database = await _opens.OpenAsync(name, login.SoftStop).WaitAsync(login.Deadline).ConfigureAwait(false);
        }
        catch (DatabaseNotFoundException)
        {
            return await RefuseAsync(login, ProtocolErrorCode.DatabaseNotFound,
                string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.DatabaseNotFound, name)).ConfigureAwait(false);
        }
        catch (DatabaseException exception)
        {
            login.OpenFailure = exception;
        }
        catch (OperationCanceledException) when (login.IsLate)
        {
            // The open goes on without this login. The login gets the timeout once more, to
            // authenticate and to hear that.
            login.OpenFailure = DatabaseServerOpens<TDatabase>.CreateRefusal(name);
            login.Extend(_authenticationTimeout);
        }

        return true;
    }

    // A server that takes passwords names its methods, and the client answers with one of them. Any
    // other server asks for no method: its authenticator alone knows what the answer means.
    private async Task<bool> AuthenticateAsync(Login login)
    {
        if (await ChallengeAsync(login, _policy.Challenge).ConfigureAwait(false) is not { } answer) { return false; }

        if (!_policy.AcceptsPasswords)
        {
            return await CheckEvidenceAsync(login, _policy.Authenticator!, answer).ConfigureAwait(false);
        }

        if (answer.IsEmpty)
        {
            return await RefuseAsync(login, ProtocolErrorCode.AuthenticationFailed,
                string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.LoginMethodMissing, _policy.Methods)).ConfigureAwait(false);
        }

        if (!LoginMethods.TryDecodeChoice(answer, out string method, out var data))
        {
            return await RefuseAsync(login, ProtocolErrorCode.ProtocolViolation, EngineErrorMessages.LoginMessageMalformed).ConfigureAwait(false);
        }

        return method switch
        {
            LoginMethods.Password => await CheckPasswordAsync(login, data).ConfigureAwait(false),
            LoginMethods.Application when _policy.Authenticator is { } authenticator => await CheckEvidenceAsync(login, authenticator, data).ConfigureAwait(false),
            _ => await RefuseAsync(login, ProtocolErrorCode.AuthenticationFailed,
                string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.LoginMethodRefused, method, _policy.Methods)).ConfigureAwait(false),
        };
    }

    private async Task<bool> CheckEvidenceAsync(Login login, DatabaseAuthenticator authenticator, ReadOnlyMemory<byte> evidence)
    {
        var startup = login.Startup;
        login.Caller = await authenticator.AuthenticateAsync(startup.Database, startup.Principal, evidence, login.Deadline).ConfigureAwait(false);
        if (login.Caller is not null) { return true; }

        string message = string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.AuthenticationFailed, startup.Principal);
        string detail = authenticator is DatabasePasswordLogin password ? password.DescribeFailure(startup.Database, startup.Principal) : message;
        return await RefuseAsync(login, ProtocolErrorCode.AuthenticationFailed, detail, message, diagnostics: null).ConfigureAwait(false);
    }

    // The client begins and the server ends: it shows its own proof only to a client that has given one.
    private async Task<bool> CheckPasswordAsync(Login login, ReadOnlyMemory<byte> clientFirst)
    {
        if (login.Database is not { } database)
        {
            // The passwords are in the database. The peer has proven nothing, so only the log says why it is not open.
            return await RefuseAsync(login, ProtocolErrorCode.Unavailable, login.OpenFailure!.Message,
                string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.PasswordsUnavailable, login.Startup.Database), diagnostics: null).ConfigureAwait(false);
        }

        // Keep the image that supplied the challenge, even if a change commits during the proof.
        var store = GetPrincipals(database);
        _checked = store.Current;
        var password = store.BeginPasswordLogin(login.Startup.Principal, _checked);
        if (!password.TryBegin(clientFirst.Span, out byte[] serverFirst))
        {
            return await RefuseAsync(login, ProtocolErrorCode.ProtocolViolation, EngineErrorMessages.LoginMessageMalformed).ConfigureAwait(false);
        }

        if (await ChallengeAsync(login, serverFirst).ConfigureAwait(false) is not { } clientFinal
            || !await CheckEvidenceAsync(login, password, clientFinal).ConfigureAwait(false))
        {
            return false;
        }

        await WriteFrameAsync(ProtocolMessageType.Authenticate, password.ServerFinal, login.Deadline).ConfigureAwait(false);
        _passwordPrincipal = password.Principal!;
        return true;
    }

    // Sends one challenge and reads its answer. Null means that the handshake is over.
    private async ValueTask<ReadOnlyMemory<byte>?> ChallengeAsync(Login login, ReadOnlyMemory<byte> challenge)
    {
        await WriteFrameAsync(ProtocolMessageType.Authenticate, challenge, login.Deadline).ConfigureAwait(false);
        if (await ReceiveAsync(login).ConfigureAwait(false) is not { } frame) { return null; }

        if (frame.Type == ProtocolMessageType.AuthenticateResponse) { return frame.Payload; }

        await RefuseAsync(login, ProtocolErrorCode.ProtocolViolation,
            string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.AuthenticationResponseExpected, frame.Type)).ConfigureAwait(false);
        return null;
    }

    // The one place that decides about an authenticated caller: whether its database can be used,
    // which role it has there, and with which session it goes on.
    private async Task<bool> AdmitAsync(Login login, ProtocolChannel channel)
    {
        var caller = login.Caller!;
        if (login.Database is not { } database)
        {
            return await RefuseAsync(login, login.OpenFailure!).ConfigureAwait(false);
        }

        _checked ??= GetPrincipals(database).Current;
        DatabaseRole role = _passwordPrincipal?.Role ?? _checked.FindRole(_policy.Authenticator!, caller);
        if (role == DatabaseRole.None)
        {
            string message = DatabaseWire.PrepareRefusal(caller, login.Startup.Database, login.Startup.Principal, out string detail, out byte[] diagnostics);
            return await RefuseAsync(login, ProtocolErrorCode.NotAuthorized, detail, message, diagnostics).ConfigureAwait(false);
        }

        if (FindRefusal(database) is { } refusal)
        {
            return await RefuseAsync(login, ProtocolErrorCode.Unavailable, refusal.Message, refusal.Message,
                DatabaseWire.ErrorDiagnostic(refusal.Code, refusal.Message)).ConfigureAwait(false);
        }

        try
        {
            await CreateDatabaseSessionAsync(database, login.Deadline).ConfigureAwait(false);
        }
        catch (DatabaseOfflineException exception)
        {
            // The database refuses every session until it is opened again (#1243).
            return await RefuseAsync(login, exception).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (!(_engine.TryGetDatabase(database.Name, out var current) && ReferenceEquals(current, database)))
        {
            // The database was closed or dropped after this login had found it.
            string message = DatabaseWire.PrepareClosedDatabase(database.Name, out byte[] diagnostics);
            return await RefuseAsync(login, ProtocolErrorCode.Unavailable, message, message, diagnostics).ConfigureAwait(false);
        }

        SetAuthenticatedPrincipal(login.Startup.Principal, caller, role);
        var agreement = channel.Negotiate(login.Version, login.Startup.Capabilities);
        await WriteFrameAsync(ProtocolMessageType.Ready, agreement.Encode(), login.Deadline).ConfigureAwait(false);
        return true;
    }

    // Only models that can change principals while serving requests need to ask again.
    // A new user of the same name has a different verifier even with the same password.
    protected bool LoginIsCurrent(DatabasePrincipalStore store)
    {
        var current = store.Current;
        if (ReferenceEquals(current, _checked)) { return true; }

        if (_passwordPrincipal is { } proven)
        {
            var principal = current.Find(proven.Name);
            if (principal is null || principal.Role != Role || !ReferenceEquals(principal.Password, proven.Password))
            { return false; }
        }
        else if (current.FindRole(_policy.Authenticator!, Principal!) != Role)
        {
            return false;
        }

        _checked = current;
        return true;
    }

    // Reads the client's next frame. Null means that the handshake is over: the client left, or it
    // said nothing until the deadline and is dropped without an error frame.
    private async ValueTask<ProtocolFrame?> ReceiveAsync(Login login)
    {
        ProtocolFrame? frame;
        try
        {
            frame = await ReadFrameAsync(login.Deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!login.IsStopped)
        {
            ReportHandshakeTimedOut();
            return null;
        }

        if (frame is null) { ReportPeerClosed(); }
        return frame;
    }

    private Task<bool> RefuseAsync(Login login, ProtocolErrorCode code, string message)
        => RefuseAsync(login, code, message, message, diagnostics: null);

    // The database of an authenticated caller cannot be used. The log keeps the engine's whole
    // message, and the peer gets it without the details of the server's files.
    private Task<bool> RefuseAsync(Login login, DatabaseException refusal)
    {
        string message = DatabaseWire.PrepareRefusal(refusal, login.Startup.Database, out var diagnostics);
        return RefuseAsync(login, ProtocolErrorCode.Unavailable, refusal.Message, message, diagnostics);
    }

    private async Task<bool> RefuseAsync(Login login, ProtocolErrorCode code, string detail, string message, byte[]? diagnostics)
    {
        ReportHandshakeRefused(login.Startup.Database, login.Startup.Principal, code, detail);
        await TryWriteErrorAsync(code, message, diagnostics).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// What a login has so far. Each step reads what the earlier ones have filled in.
    /// </summary>
    private sealed class Login : IDisposable
    {
        private readonly CancellationToken _lifetime;
        private readonly CancellationTokenSource _timeout;
        private CancellationTokenSource? _extension;

        internal Login(TimeSpan timeout, CancellationToken lifetime, CancellationToken softStop)
        {
            _lifetime = lifetime;
            SoftStop = softStop;
            _timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime, softStop);
            _timeout.CancelAfter(timeout);
            Deadline = _timeout.Token;
        }

        internal CancellationToken SoftStop { get; }

        /// <summary>
        /// Gets the token of the time that the login has left. It also ends with the session and the server.
        /// </summary>
        internal CancellationToken Deadline { get; private set; }

        /// <summary>
        /// Gets whether the session or the server ends, so that a canceled step is no timeout.
        /// </summary>
        internal bool IsStopped => _lifetime.IsCancellationRequested || SoftStop.IsCancellationRequested;

        /// <summary>
        /// Gets whether the login has used up its authentication timeout.
        /// </summary>
        internal bool IsLate => _timeout.IsCancellationRequested && !IsStopped;

        /// <summary>
        /// Gets or sets what the client asked for. The names are empty until it has said so.
        /// </summary>
        internal ProtocolStartupMessage Startup { get; set; } = new(default, string.Empty, string.Empty);

        internal ProtocolVersion Version { get; set; }

        /// <summary>
        /// Gets or sets the open database, or null while <see cref="OpenFailure"/> says why there is none.
        /// </summary>
        internal TDatabase? Database { get; set; }

        /// <summary>
        /// Gets or sets why the database cannot be used. Only an authenticated peer may learn it.
        /// </summary>
        internal DatabaseException? OpenFailure { get; set; }

        /// <summary>
        /// Gets or sets who the client is, as the authenticator proved it.
        /// </summary>
        internal ClaimsPrincipal? Caller { get; set; }

        /// <summary>
        /// Gives a late login the timeout once more.
        /// </summary>
        internal void Extend(TimeSpan timeout)
        {
            _extension = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, SoftStop);
            _extension.CancelAfter(timeout);
            Deadline = _extension.Token;
        }

        public void Dispose()
        {
            _timeout.Dispose();
            _extension?.Dispose();
        }
    }
}
