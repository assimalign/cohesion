using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Client.Internal;

// An authenticated transport. Only the pool owns connectors; callers receive a new lease per rent.
[global::System.Diagnostics.DebuggerDisplay("DatabaseConnector {Database,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Client.Internal.DatabaseConnector.DebugView))]
internal sealed class DatabaseConnector
{
    private static readonly string _errorDatabaseConnectorDialAsyncFailure = ErrorMessages.DatabaseConnectorDialAsyncFailure;

    private readonly IDuplexConnectionFactory _connectionFactory;
    private readonly DatabaseConnectionSettings _settings;
    private readonly string? _password;
    private readonly PasswordKeyCache _passwordKey;

    private IDuplexConnection? _connection;
    private ProtocolFrameReader? _reader;
    private ProtocolFrameWriter? _writer;
    private ClientFrameWriter? _exchangeWriter;
    private volatile bool _isOpen;
    private bool _isClosed;
    private int _opened;
    private ProtocolTransactionStatus? _transactionStatus;
    private bool _hasRetainedState;

    internal DatabaseConnector(DatabaseClient owner, IDuplexConnectionFactory connectionFactory,
        ProtocolMessageFamily family, string database, PasswordKeyCache passwordKey)
    {
        _connectionFactory = connectionFactory;
        Owner = owner;
        _settings = owner.Settings;
        Family = family;
        Database = database;
        Principal = _settings.Principal;
        _password = _settings.Password;
        _passwordKey = passwordKey;
    }

    internal DatabaseClient Owner { get; }

    /// <summary>
    /// Gets the database this connection is bound to.
    /// </summary>
    public string Database { get; }

    /// <summary>
    /// Gets the principal this connection authenticated as.
    /// </summary>
    public string Principal { get; }

    /// <summary>
    /// Gets the protocol version negotiated with the server.
    /// </summary>
    public ProtocolVersion ServerVersion { get; private set; }

    /// <summary>
    /// Gets whether the session and transport still report an open connection.
    /// </summary>
    /// <remarks>
    /// A complete error response can leave the session open. The peer can also end a session
    /// while the transport still reports it open. <see cref="HasEnded"/> checks for that case
    /// between exchanges.
    /// </remarks>
    public bool IsOpen => _isOpen && _connection is { State: ConnectionState.Open or ConnectionState.Opening };

    /// <summary>Gets the message family fixed when the owning pool was created.</summary>
    public ProtocolMessageFamily Family { get; }

    /// <summary>Gets the capabilities agreed during startup.</summary>
    public IReadOnlyList<string> Capabilities { get; private set; } = Array.Empty<string>();

    // A transport can close with a terminal Error still buffered. An admitted lease may
    // consume that error once even when the transport reports that it has closed.
    internal bool CanExecute => _isOpen && !_isClosed;

    internal void Invalidate() => _isOpen = false;

    /// <summary>
    /// Dials the transport and runs the startup, authenticate and ready handshake.
    /// </summary>
    /// <remarks>
    /// The owning client calls this once, before the first rental. If a write fails, a rejection
    /// sent by the server takes precedence over the transport failure.
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <exception cref="DatabaseClientException">
    /// A failed dial gives <see cref="ProtocolErrorCode.ConnectionFailure"/>. A handshake rejection
    /// carries the server's code. A malformed rejection gives
    /// <see cref="ProtocolErrorCode.ProtocolViolation"/>.
    /// A transport failure without a rejection gives <see cref="ProtocolErrorCode.Internal"/>.
    /// Dial and transport failures keep the original exception as the inner exception.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> cancels the dial or the handshake; a dial failure the transport reports after the cancellation is its inner exception.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the connection, or an object the connection factory needs, is disposed.</exception>
    internal async ValueTask OpenAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_isClosed, this);

        if (_isOpen)
        {
            return;
        }

        long startTimestamp = DatabaseClientEventSource.Log.GetTimestamp();

        // A failed open is captured by the filter, which declines it, and written from the finally,
        // once what the open threw from has unwound.
        DatabaseClientException? openFailure = null;
        try
        {
            _connection = await DialAsync(cancellationToken).ConfigureAwait(false);

            Stream stream = _connection.AsStream();
            var channel = new ProtocolChannel(stream, Family, leaveOpen: true);
            _reader = channel.Reader;
            _writer = channel.Writer;
            _exchangeWriter = new ClientFrameWriter(_writer, Family);

            var startup = new ProtocolStartupMessage(ProtocolVersion.Current, Database, Principal)
            { Capabilities = Family.Capabilities.Select(capability => capability.Name).ToArray() };
            await WriteFrameAsync(ProtocolMessageType.Startup, startup.Encode(), cancellationToken).ConfigureAwait(false);

            await AuthenticateAsync(cancellationToken).ConfigureAwait(false);

            ProtocolFrame ready = await ExpectAnswerAsync(ProtocolMessageType.Ready, ErrorMessages.ConnectorOpenAsyncDatabaseClient2, cancellationToken).ConfigureAwait(false);
            try
            {
                var agreement = ProtocolReadyMessage.Decode(ready.Payload.Span);
                channel.SetAgreement(agreement);
                ServerVersion = agreement.Version;
                Capabilities = channel.Capabilities;
                _transactionStatus = ProtocolTransactionStatus.Idle;
            }
            catch (ProtocolException exception)
            {
                var code = ProtocolErrorCode.ProtocolViolation;
                if (ready.Payload.Length >= 2 * sizeof(ushort))
                {
                    int position = 0;
                    var version = new ProtocolVersion(ProtocolPayload.ReadUInt16(ready.Payload.Span, ref position),
                        ProtocolPayload.ReadUInt16(ready.Payload.Span, ref position));
                    if (!ProtocolVersion.TryNegotiate(version, out _)) { code = ProtocolErrorCode.UnsupportedVersion; }
                }
                throw MarkBroken(Owner.CreateException(code, exception.Message, exception));
            }
        }
        catch (DatabaseClientException exception) when (CaptureOpenFailure(exception, out openFailure))
        {
            // Unreachable: the filter records the failure and declines it, so it propagates
            // unchanged.
            throw;
        }
        finally
        {
            if (openFailure is not null)
            {
                DatabaseClientEventSource.Log.ConnectionOpenFailed(this, openFailure, startTimestamp);
            }
        }

        _isOpen = true;

        // The flag the first close exchanges: a connection that opened is counted closed once.
        Volatile.Write(ref _opened, 1);
        DatabaseClientEventSource.Log.ConnectionOpened(this, startTimestamp);
    }

    // Answers the server's challenge. A server that takes passwords names its login methods. Any
    // other server asks for no method and gets no evidence, because an application's own
    // authenticator is unknown to this client.
    private async ValueTask AuthenticateAsync(CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> challenge = (await ExpectChallengeAsync(cancellationToken).ConfigureAwait(false)).Payload;
        if (challenge.IsEmpty)
        {
            // A server that knows the password asks for it. A peer that does not ask may be another one.
            if (_password is not null)
            {
                throw RefuseLogin(ErrorMessages.PasswordNotRequested);
            }

            await WriteFrameAsync(ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!LoginMethods.TryDecodeChallenge(challenge.Span, out string[] methods))
        {
            throw MarkBroken(Owner.CreateException(ProtocolErrorCode.ProtocolViolation, ErrorMessages.LoginMessageMalformed));
        }

        if (_password is null)
        {
            if (!methods.Contains(LoginMethods.Application))
            {
                throw RefuseLogin(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PasswordRequired, string.Join(", ", methods)));
            }

            await WriteFrameAsync(ProtocolMessageType.AuthenticateResponse, LoginMethods.EncodeChoice(LoginMethods.Application, []), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!methods.Contains(LoginMethods.Password))
        {
            throw RefuseLogin(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PasswordNotAccepted, string.Join(", ", methods)));
        }

        await ProvePasswordAsync(_password, cancellationToken).ConfigureAwait(false);
    }

    // The password itself never leaves the client. Each side proves with a signature over the whole
    // exchange that it knows it, and the server's proof is the last message.
    private async ValueTask ProvePasswordAsync(string password, CancellationToken cancellationToken)
    {
        string nonce = ScramSha256.CreateNonce();
        string clientFirst = ScramSha256.WriteClientFirst(nonce);
        await WriteFrameAsync(ProtocolMessageType.AuthenticateResponse,
            LoginMethods.EncodeChoice(LoginMethods.Password, Encoding.UTF8.GetBytes(ScramSha256.Header + clientFirst)), cancellationToken).ConfigureAwait(false);

        ProtocolFrame answer = await ExpectChallengeAsync(cancellationToken).ConfigureAwait(false);
        if (!ScramSha256.TryReadServerFirst(answer.Payload.Span, nonce, out string serverFirst, out nonce, out byte[] salt, out int rounds))
        {
            throw MarkBroken(Owner.CreateException(ProtocolErrorCode.ProtocolViolation, ErrorMessages.LoginMessageMalformed));
        }

        byte[] key = await _passwordKey.GetAsync(password, salt, rounds, cancellationToken).ConfigureAwait(false);
        byte[] clientKey = ScramSha256.GetClientKey(key);
        string clientFinal = ScramSha256.WriteClientFinal(ScramSha256.Header, nonce);
        string conversation = ScramSha256.GetConversation(clientFirst, serverFirst, clientFinal);
        byte[] proof = ScramSha256.Combine(clientKey, ScramSha256.GetStoredKey(clientKey), conversation);
        await WriteFrameAsync(ProtocolMessageType.AuthenticateResponse,
            Encoding.UTF8.GetBytes(ScramSha256.AddProof(clientFinal, proof)), cancellationToken).ConfigureAwait(false);

        answer = await ExpectChallengeAsync(cancellationToken).ConfigureAwait(false);
        if (!ScramSha256.TryReadServerFinal(answer.Payload.Span, out byte[] signature))
        {
            throw MarkBroken(Owner.CreateException(ProtocolErrorCode.ProtocolViolation, ErrorMessages.LoginMessageMalformed));
        }

        if (!CryptographicOperations.FixedTimeEquals(signature, ScramSha256.Sign(ScramSha256.GetServerKey(key), conversation)))
        {
            throw RefuseLogin(ErrorMessages.ServerProofWrong);
        }
    }

    private ValueTask<ProtocolFrame> ExpectChallengeAsync(CancellationToken cancellationToken)
        => ExpectAnswerAsync(ProtocolMessageType.Authenticate, ErrorMessages.ConnectorOpenAsyncDatabaseClient, cancellationToken);

    // Reads the server's next frame of the handshake. An error in its place is the server's refusal.
    private async ValueTask<ProtocolFrame> ExpectAnswerAsync(ProtocolMessageType type, string failure, CancellationToken cancellationToken)
    {
        ProtocolFrame frame = await ExpectFrameAsync(cancellationToken).ConfigureAwait(false);
        if (frame.Type is ProtocolMessageType.Error or ProtocolMessageType.Diagnostics)
        {
            throw await FromErrorFrameAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        return frame.Type == type
            ? frame
            : throw MarkBroken(Owner.CreateException(ProtocolErrorCode.ProtocolViolation, string.Format(CultureInfo.CurrentCulture, failure, frame.Type)));
    }

    private DatabaseClientException RefuseLogin(string message) => MarkBroken(Owner.CreateException(ProtocolErrorCode.AuthenticationFailed, message));

    /// <summary>
    /// Records a failed open and declines it, so the exception filter that calls it never catches;
    /// the open writes the failure from its finally.
    /// </summary>
    /// <returns>Always false.</returns>
    private static bool CaptureOpenFailure(DatabaseClientException exception, out DatabaseClientException? captured)
    {
        captured = exception;
        return false;
    }

    /// <summary>
    /// Dials the transport. A failure of the connection factory (a refused or unreachable
    /// endpoint, a TLS handshake failure, a connect timeout) becomes a
    /// <see cref="DatabaseClientException"/> with <see cref="ProtocolErrorCode.ConnectionFailure"/>,
    /// the endpoint in its message and the factory's exception as its inner exception, the way
    /// Npgsql's connector wraps a failed connect in <c>NpgsqlException</c>.
    /// </summary>
    /// <remarks>
    /// The caller's cancellation and a disposed object propagate unchanged. A failure the
    /// transport reports after the caller canceled (a socket aborted by the cancellation, say)
    /// is the caller's cancellation too: it becomes an <see cref="OperationCanceledException"/>
    /// for the caller's token, with the transport's exception inside, as Npgsql checks the
    /// caller's token before it classifies a failed connect. A cancellation the caller did not
    /// request is the transport's own timeout (the TLS layer cancels a handshake that outlives
    /// its timeout), so it is wrapped as a dial failure too, as Npgsql turns such a cancellation
    /// into a timeout.
    /// </remarks>
    private async ValueTask<IDuplexConnection> DialAsync(CancellationToken cancellationToken)
    {
        EndPoint endPoint = _settings.EndPoint!;

        try
        {
            return await _connectionFactory.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw Owner.CreateException(ProtocolErrorCode.ConnectionFailure, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConnectorDialAsyncDatabaseClient, Describe(endPoint)), exception);
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && exception is not (OperationCanceledException or ObjectDisposedException or OutOfMemoryException))
        {
            throw new OperationCanceledException(_errorDatabaseConnectorDialAsyncFailure, exception, cancellationToken);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or ObjectDisposedException or OutOfMemoryException))
        {
            // Broad on purpose: IDuplexConnectionFactory is an open seam and each transport throws its
            // own types (SocketException, IOException, AuthenticationException, TimeoutException,
            // ConnectionAbortedException), so a list would let the next transport's failure escape.
            throw Owner.CreateException(ProtocolErrorCode.ConnectionFailure, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConnectorDialAsyncDatabaseClient2, Describe(endPoint), exception.Message), exception);
        }
    }

    /// <summary>
    /// Names an endpoint the way a reader writes it: <c>host:port</c> for a
    /// <see cref="DnsEndPoint"/> (whose own text adds the address family, as in
    /// <c>Unspecified/host:port</c>), with an IPv6 literal in brackets, and the endpoint's own
    /// text otherwise.
    /// </summary>
    private static string Describe(EndPoint endPoint)
        => endPoint switch
        {
            DnsEndPoint dns when dns.Host.Contains(':') && !dns.Host.StartsWith('[') => $"[{dns.Host}]:{dns.Port}",
            DnsEndPoint dns => $"{dns.Host}:{dns.Port}",
            _ => endPoint.ToString() ?? endPoint.GetType().Name,
        };

    /// <summary>
    /// Names the endpoint the connection dials, for the event source.
    /// </summary>
    internal string DescribeEndPoint() => Describe(_settings.EndPoint!);

    internal async ValueTask<TResult> ExecuteAsync<TResult>(DatabaseProtocolExchange<TResult> exchange, CancellationToken cancellationToken = default)
    {
        try
        {
            // An admitted exchange owns cancellation on an open, empty transport (#1313).
            // Do not bypass its core and cancellation hooks on that normal path.
            if (HasEnded())
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProtocolFrame? terminal;
                try { terminal = await _reader!.ReadFrameAsync(cancellationToken).ConfigureAwait(false); }
                catch (InvalidOperationException exception)
                {
                    throw new IOException(ErrorMessages.ResponseReadClosed, exception);
                }
                if (terminal is null)
                {
                    throw MarkBroken(Owner.CreateException(ProtocolErrorCode.Internal, ErrorMessages.ConnectionNotOpen));
                }
                if (terminal.Value.Type is not (ProtocolMessageType.Error or ProtocolMessageType.Diagnostics))
                {
                    throw MarkBroken(Owner.CreateException(ProtocolErrorCode.ProtocolViolation,
                        string.Format(CultureInfo.CurrentCulture, ErrorMessages.TerminalFrameUnexpected, terminal.Value.Type)));
                }
                throw await FromErrorFrameAsync(terminal.Value, cancellationToken).ConfigureAwait(false);
            }
            TResult result;
            _exchangeWriter!.BeginExchange();
            try
            {
                result = await exchange.ExecuteAsync(_reader!, _exchangeWriter, cancellationToken).ConfigureAwait(false);
            }
            catch when (exchange.IsResponseComplete && (_exchangeWriter.RequiresTransactionStatus || exchange.ExpectsTransactionStatus))
            {
                // Preserve the original statement exception, even if its trailing status is broken.
                try { await ReadTransactionStatusAsync().ConfigureAwait(false); }
                catch { _isOpen = false; }
                throw;
            }
            if (_exchangeWriter.RequiresTransactionStatus || exchange.ExpectsTransactionStatus)
            { await ReadTransactionStatusAsync().ConfigureAwait(false); }
            return result;
        }
        catch (DatabaseClientException exception) when (exception.Code == ProtocolErrorCode.ConnectionFailure)
        {
            // Only the dial raises the client-local code, so an exchange that reports it decoded it
            // from a server's error frame: a peer that is not a conforming server. The decoded
            // exception is not kept as the inner exception, so no exception chain carries the code
            // for anything but a failed dial.
            throw MarkBroken(Owner.CreateException(ProtocolErrorCode.ProtocolViolation, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConnectorExecuteAsyncDatabaseClient, nameof(ProtocolErrorCode.ConnectionFailure), exception.Message)));
        }
        catch (ProtocolException exception)
        {
            throw MarkBroken(Owner.CreateException(ProtocolErrorCode.ProtocolViolation, exception.Message, exception));
        }
        catch (Exception exception) when (IsTransportFailure(exception) && _exchangeWriter!.HasUnfinishedWrite)
        {
            throw await FromWriteFailureAsync(exception, ErrorMessages.ConnectorExecuteAsyncDatabaseClient2,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
            throw MarkBroken(Owner.CreateException(ProtocolErrorCode.Internal, ErrorMessages.ConnectorExecuteAsyncDatabaseClient2, exception));
        }
        catch (OperationCanceledException exception)
        {
            // A broken exchange cannot be reused. End the transport now so a peer blocked
            // delivering its response can release server resources before this lease is disposed.
            _isOpen = false;
            try { _connection?.Abort(); }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            { exception.Data[nameof(DatabaseConnector)] = cleanup; } // Preserve cancellation for open transport implementations.
            throw;
        }
        catch (Exception exception) when (ObserveFailure(exception, exchange.IsResponseComplete))
        {
            // Unreachable: the filter observes the failure and declines it.
            throw;
        }
    }

    // A filter, so that a refusal passes without another throw.
    private bool ObserveFailure(Exception exception, bool isResponseComplete)
    {
        if (exception is DatabaseClientException failure) { DatabaseClientEventSource.Log.ExchangeFailed(this, failure); }

        // The exchange knows whether it consumed a terminal, reusable response.
        if (!isResponseComplete) { _isOpen = false; }
        return false;
    }

    private async ValueTask ReadTransactionStatusAsync()
    {
        // Result/terminal error already arrived. Caller cancellation can no longer cancel
        // the statement; finish protocol bookkeeping with a bounded cleanup token.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _transactionStatus = null;
        var frame = await _reader!.ReadFrameAsync(timeout.Token).ConfigureAwait(false);
        if (frame is null || frame.Value.Type != ProtocolMessageType.Ready)
        { throw new ProtocolException(ErrorMessages.TransactionStatusMissing); }
        var ready = ProtocolTransactionStatusMessage.Decode(frame.Value.Payload.Span);
        _transactionStatus = ready.Status;
        _hasRetainedState = ready.HasRetainedState;
    }

    // Return owns the connector exclusively, after the lease joined its last exchange. No pool lock
    // is held across this I/O.
    internal async ValueTask<bool> ResetAsync()
    {
        if (_transactionStatus is null) { return false; }
        if (_transactionStatus == ProtocolTransactionStatus.Idle && !_hasRetainedState) { return true; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            if (_transactionStatus != ProtocolTransactionStatus.Idle)
            { await ExecuteAsync(new TransactionRollbackExchange(Family, "ROLLBACK"), timeout.Token).ConfigureAwait(false); }
            if (_transactionStatus != ProtocolTransactionStatus.Idle) { return false; }
            if (_hasRetainedState)
            {
                if (Family.ResetStatement is not { } reset) { return false; }
                await ExecuteAsync(new TransactionRollbackExchange(Family, reset), timeout.Token).ConfigureAwait(false);
            }
            return _transactionStatus == ProtocolTransactionStatus.Idle && !_hasRetainedState;
        }
        catch
        {
            _isOpen = false;
            return false;
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("TransactionRollbackExchange")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Client.Internal.DatabaseConnector.TransactionRollbackExchange.DebugView))]
    private sealed class TransactionRollbackExchange : DatabaseProtocolExchange<bool>
    {
        private readonly string _statement;

        internal TransactionRollbackExchange(ProtocolMessageFamily family, string statement)
            : base(family, transactionStatus: true)
        {
            _statement = statement;
        }

        protected override async ValueTask<bool> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer,
            CancellationToken cancellationToken)
        {
            // The Execute identifier is shared. Documents uses JSON parameters and two completion counts.
            bool documents = Family.Name == "Documents";
            const byte execute = 64;
            byte complete = documents ? (byte)66 : (byte)67;
            if (!Family.Supports((ProtocolMessageType)execute) || !Family.Supports((ProtocolMessageType)complete))
            { throw new ProtocolException(ErrorMessages.TransactionResetInvalid); }
            var payload = new List<byte>();
            ProtocolPayload.WriteString(payload, _statement);
            if (documents)
            {
                ProtocolPayload.WriteInt32(payload, 2);
                payload.Add((byte)'{');
                payload.Add((byte)'}');
            }
            else { ProtocolPayload.WriteInt32(payload, 0); }
            await writer.WriteFrameAsync(new ProtocolFrame((ProtocolMessageType)execute, payload.ToArray()), cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            var frame = await reader.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
            if (frame is null || (byte)frame.Value.Type != complete || frame.Value.Payload.Length != (documents ? 2 : 1) * sizeof(long))
            { throw new ProtocolException(ErrorMessages.TransactionResetInvalid); }
            int position = 0;
            if (ProtocolPayload.ReadInt64(frame.Value.Payload.Span, ref position) != 0 ||
                (documents && ProtocolPayload.ReadInt64(frame.Value.Payload.Span, ref position) != 0))
            { throw new ProtocolException(ErrorMessages.TransactionResetInvalid); }
            return true;
        }

        private sealed class DebugView
        {
            private readonly global::Assimalign.Cohesion.Database.Client.Internal.DatabaseConnector.TransactionRollbackExchange _target;

            public DebugView(global::Assimalign.Cohesion.Database.Client.Internal.DatabaseConnector.TransactionRollbackExchange value)
            {
                _target = value;
            }

            public global::Assimalign.Cohesion.Database.Protocol.ProtocolMessageFamily Family => _target.Family;
        }
    }

    /// <summary>
    /// Checks a session between exchanges. The pool has popped it or the lease has admitted
    /// its sole operation, so no reader can overlap the check.
    /// </summary>
    internal bool HasEnded()
    {
        try
        {
            if (!IsOpen || _connection!.ConnectionClosed.IsCancellationRequested)
            {
                return true;
            }

            var input = _connection.Input;
            if (!input.TryRead(out var result))
            {
                return false;
            }
            try
            {
                return !result.Buffer.IsEmpty || result.IsCompleted;
            }
            finally
            {
                // A held lease still needs the terminal frame, even a fragmented header.
                input.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
            }
        }
        catch (Exception exception) when (IsTransportFailure(exception) ||
            exception is InvalidOperationException or OperationCanceledException)
        {
            return true;
        }
    }

    /// <summary>
    /// Closes the wire connection for real: best-effort terminate frame, then
    /// transport teardown. Idempotent.
    /// </summary>
    internal async ValueTask CloseAsync()
    {
        if (_isClosed)
        {
            return;
        }

        _isClosed = true;

        // _isClosed is checked and set without synchronization, so the gauge counts the close of
        // an opened connection behind its own exchange.
        if (Interlocked.Exchange(ref _opened, 0) == 1)
        {
            DatabaseClientEventSource.Log.ConnectionClosed(this);
        }

        if (_isOpen && _writer is not null)
        {
            _isOpen = false;

            try
            {
                await _writer.WriteFrameAsync(new ProtocolFrame(ProtocolMessageType.Terminate, ReadOnlyMemory<byte>.Empty)).ConfigureAwait(false);
                await _writer.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Best effort; the server may already be gone.
            }
        }

        _isOpen = false;

        if (_reader is not null)
        {
            await _reader.DisposeAsync().ConfigureAwait(false);
        }

        if (_writer is not null)
        {
            await _writer.DisposeAsync().ConfigureAwait(false);
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask WriteFrameAsync(ProtocolMessageType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        try
        {
            await _exchangeWriter!.WriteFrameAsync(new ProtocolFrame(type, payload), cancellationToken).ConfigureAwait(false);
            await _exchangeWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
            throw await FromWriteFailureAsync(exception, ErrorMessages.WriteFrameAsyncDatabaseClient,
                cancellationToken).ConfigureAwait(false);
        }
    }

    // The server can send its reason and close while a write is in flight. A partial response
    // can precede that reason. One deadline covers all frames through the final Error. Only a
    // failed write leaves frames unread. After any other failure the server may still be waiting
    // for the rest of the request, and the read would last until the deadline.
    private async ValueTask<DatabaseClientException> FromWriteFailureAsync(Exception failure,
        string message, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (!timeout.IsCancellationRequested &&
                await _reader!.ReadFrameAsync(timeout.Token).ConfigureAwait(false) is { } frame)
            {
                if (frame.Type is ProtocolMessageType.Error or ProtocolMessageType.Diagnostics)
                {
                    return await FromErrorFrameAsync(frame, timeout.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception read) when (IsTransportFailure(read) ||
            read is InvalidOperationException or ProtocolException or OperationCanceledException or DatabaseClientException)
        {
            // Keep the original failure if the read fails, also behind Diagnostics, or the wait ends.
        }
        return MarkBroken(Owner.CreateException(ProtocolErrorCode.Internal, message, failure));
    }

    /// <summary>
    /// Tells whether an exception is the transport failing under an open connection. A
    /// <see cref="SocketException"/> is one of them: the TCP transport completes the connection's
    /// input with the raw socket error when the peer resets the connection, and a
    /// <see cref="SocketException"/> is not an <see cref="IOException"/>.
    /// </summary>
    private static bool IsTransportFailure(Exception exception)
        => exception is IOException or SocketException or ConnectionAbortedException or ConnectionResetException;

    /// <summary>
    /// Reads the next frame, translating transport failures and unexpected
    /// end-of-stream into client exceptions that mark the connection broken.
    /// </summary>
    private async ValueTask<ProtocolFrame> ExpectFrameAsync(CancellationToken cancellationToken)
    {
        ProtocolFrame? frame;

        try
        {
            frame = await _reader!.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ProtocolException exception)
        {
            throw MarkBroken(Owner.CreateException(ProtocolErrorCode.ProtocolViolation, exception.Message, exception));
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
            throw MarkBroken(Owner.CreateException(ProtocolErrorCode.Internal, ErrorMessages.ExpectFrameAsyncDatabaseClient, exception));
        }

        if (frame is null)
        {
            throw MarkBroken(Owner.CreateException(ProtocolErrorCode.Internal, ErrorMessages.HandshakeClosed));
        }

        return frame.Value;
    }

    private DatabaseClientException MarkBroken(DatabaseClientException exception)
    {
        // An open that fails never opened, so its failure is ConnectionOpenFailed, not a break.
        if (_isOpen)
        {
            DatabaseClientEventSource.Log.ConnectionBroken(this, exception);
        }

        _isOpen = false;
        return exception;
    }

    /// <summary>
    /// Translates a terminal error into a client exception carrying the server's wire code.
    /// </summary>
    /// <remarks>
    /// A malformed error payload, or one that carries the client-local
    /// <see cref="ProtocolErrorCode.ConnectionFailure"/> code no conforming server sends, is a
    /// <see cref="ProtocolErrorCode.ProtocolViolation"/>, so the code keeps meaning a failed dial.
    /// </remarks>
    private async ValueTask<DatabaseClientException> FromErrorFrameAsync(ProtocolFrame frame, CancellationToken cancellationToken)
    {
        ProtocolErrorMessage error;
        IReadOnlyList<ProtocolDiagnostic> diagnostics = [];
        try
        {
            if (frame.Type == ProtocolMessageType.Diagnostics)
            {
                diagnostics = ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries;
                frame = await ExpectFrameAsync(cancellationToken).ConfigureAwait(false);
                if (frame.Type != ProtocolMessageType.Error)
                {
                    throw new ProtocolException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.TerminalFrameUnexpected, frame.Type));
                }
            }
            error = ProtocolErrorMessage.Decode(frame.Payload.Span);
        }
        catch (ProtocolException exception)
        {
            return MarkBroken(Owner.CreateException(ProtocolErrorCode.ProtocolViolation, exception.Message, exception));
        }

        if (error.Code == ProtocolErrorCode.ConnectionFailure)
        {
            return MarkBroken(Owner.CreateException(ProtocolErrorCode.ProtocolViolation, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConnectorExecuteAsyncDatabaseClient, nameof(ProtocolErrorCode.ConnectionFailure), error.Message)));
        }

        return MarkBroken(Owner.CreateException(error.Code, error.Message, diagnostics: ClientDiagnostics.Decode(diagnostics)));
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Client.Internal.DatabaseConnector _target;

        public DebugView(global::Assimalign.Cohesion.Database.Client.Internal.DatabaseConnector value)
        {
            _target = value;
        }

        public string Database => _target.Database;
        public string Principal => _target.Principal;
        public global::Assimalign.Cohesion.Database.Protocol.ProtocolVersion ServerVersion => _target.ServerVersion;
        public global::Assimalign.Cohesion.Database.Protocol.ProtocolMessageFamily Family => _target.Family;
        public global::System.Collections.Generic.IReadOnlyList<string> Capabilities => _target.Capabilities;
    }
}
