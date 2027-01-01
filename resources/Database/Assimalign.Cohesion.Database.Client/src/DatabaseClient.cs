using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Client.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Client;

/// <summary>
/// A pooling database client: rents authenticated connections to one database on one server,
/// reusing sessions across rents.
/// </summary>
/// <remarks>
/// <para>
/// Client construction performs no I/O. A slot semaphore bounds the total
/// connections at the settings' pool size, and an idle stack reuses authenticated sessions.
/// </para>
/// <para>
/// Renting returns an open, authenticated <see cref="DatabaseConnection"/>; disposing a rented
/// connection returns it to the pool (healthy connections keep their server session alive for the
/// next rent). Disposing the client closes every pooled connection; outstanding rentals close when
/// they are returned.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DatabaseClient")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Client.DatabaseClient.DebugView))]
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class DatabaseClient : IAsyncDisposable
{
    private readonly IDuplexConnectionFactory _connectionFactory;
    private readonly ProtocolMessageFamily _family;
    private readonly PasswordKeyCache _passwordKey = new();
    private readonly ConcurrentStack<DatabaseConnector> _idle = new();
    private readonly SemaphoreSlim _slots;
    // Serializes semaphore entry/release/disposal and idle-stack admission/removal. Never held
    // across frame I/O, cancellation callbacks or EventSource writes (listeners may dispose us).
    private readonly object _poolLock = new();
    private readonly CancellationTokenSource _disposeCancellation = new();
    private int _waitingRents;
    private TaskCompletionSource? _waitersCompletion;
    private int _isDisposed;

    /// <summary>
    /// Initializes a pool for one message family. Connections dial lazily.
    /// </summary>
    /// <param name="options">The connection settings and transport factory.</param>
    /// <param name="family">The model's message family.</param>
    /// <exception cref="ArgumentNullException">The options or the family are null.</exception>
    /// <exception cref="ArgumentException">The options are incomplete or invalid.</exception>
    protected DatabaseClient(DatabaseClientOptions options, ProtocolMessageFamily family)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(family);

        if (options.Settings is null)
        {
            throw new ArgumentException(ErrorMessages.DatabaseClientCreateArgument, nameof(options));
        }
        if (options.ConnectionFactory is null)
        {
            throw new ArgumentException(ErrorMessages.DatabaseClientCreateArgument2, nameof(options));
        }
        if (DatabaseFileNames.GetRefusalMessage(options.Settings.Database) is { } refusal)
        {
            throw new ArgumentException(refusal, nameof(options));
        }
        if (options.Settings.EndPoint is null)
        {
            throw new ArgumentException(ErrorMessages.DatabaseClientCreateArgument4, nameof(options));
        }
        if (options.Settings.MaxPoolSize <= 0)
        {
            throw new ArgumentException(ErrorMessages.DatabaseClientCreateArgument5, nameof(options));
        }

        Settings = options.Settings;
        _connectionFactory = options.ConnectionFactory;
        _family = family;
        _slots = new SemaphoreSlim(Settings.MaxPoolSize, Settings.MaxPoolSize);
    }

    /// <summary>
    /// Creates a fresh model connection. The pool attaches its session before returning it.
    /// </summary>
    /// <returns>An unbound connection.</returns>
    protected abstract DatabaseConnection CreateConnectionCore();

    /// <summary>
    /// Creates the model's exception for a shared failure.
    /// </summary>
    /// <param name="code">The server or client-local protocol error code.</param>
    /// <param name="message">The failure description.</param>
    /// <param name="diagnostics">The decoded diagnostics, empty when absent.</param>
    /// <param name="innerException">The underlying cause, if any.</param>
    /// <returns>The model exception.</returns>
    protected abstract DatabaseClientException CreateExceptionCore(ProtocolErrorCode code, string message,
        IReadOnlyList<Diagnostic> diagnostics, Exception? innerException);

    internal DatabaseClientException CreateException(ProtocolErrorCode code, string message,
        Exception? innerException = null, IReadOnlyList<Diagnostic>? diagnostics = null)
    {
        return CreateExceptionCore(code, message, diagnostics ?? [], innerException);
    }

    /// <summary>
    /// Gets the connection settings the client was composed with.
    /// </summary>
    public DatabaseConnectionSettings Settings { get; }

    /// <summary>
    /// Rents an authenticated connection, waiting when the pool is exhausted.
    /// </summary>
    /// <remarks>
    /// The pool checks idle sessions locally and closes any that have ended. If none remain,
    /// it dials a new connection. A server rejection can arrive even if a handshake write fails.
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token for the operation, including the wait for a free slot.</param>
    /// <returns>A new lease over an open authenticated session; dispose it to return the session to the pool. The lease remains disposed even if the session is rented again.</returns>
    /// <exception cref="ObjectDisposedException">Thrown when the client, or an object its connection factory needs, is disposed.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> cancels the wait for a slot, the dial or the handshake; a dial failure the transport reports after the cancellation is its inner exception.</exception>
    /// <exception cref="DatabaseClientException">
    /// An invalid database name gives <see cref="ProtocolErrorCode.DatabaseNotFound"/> before
    /// reuse or dialing. A failed dial gives <see cref="ProtocolErrorCode.ConnectionFailure"/>,
    /// the endpoint in the message and the transport exception as the inner exception. A handshake
    /// rejection carries the server's wire code. A protocol error gives
    /// <see cref="ProtocolErrorCode.ProtocolViolation"/>. A disconnect without a rejection gives
    /// <see cref="ProtocolErrorCode.Internal"/> with the transport exception, if any, inside.
    /// </exception>
    public async ValueTask<DatabaseConnection> ConnectAsync(CancellationToken cancellationToken = default)
    {
        long waitStartTimestamp = DatabaseClientEventSource.Log.GetPoolTimestamp();

        CancellationTokenSource waiting;
        Task slot;
        lock (_poolLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _isDisposed) != 0, this);
            waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCancellation.Token);
            slot = _slots.WaitAsync(waiting.Token);
            _waitingRents++;
        }
        try
        {
            await slot.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _isDisposed) != 0)
        {
            throw new ObjectDisposedException(GetType().FullName);
        }
        finally
        {
            waiting.Dispose();
            lock (_poolLock)
            {
                if (--_waitingRents == 0)
                {
                    _waitersCompletion?.TrySetResult();
                }
            }
        }

        long waitEndTimestamp = waitStartTimestamp == 0 ? 0 : Stopwatch.GetTimestamp();

        DatabaseConnector connection;
        bool reused;
        try
        {
            // Settings are mutable. Check one snapshot before returning an idle lease or dialing.
            string database = Settings.Database ?? string.Empty;
            if (DatabaseFileNames.GetRefusalMessage(database) is { } refusal)
            {
                throw CreateException(ProtocolErrorCode.DatabaseNotFound, refusal);
            }

            // Prefer an idle, still-healthy connection — this is the session
            // reuse the pool exists for.
            while (true)
            {
                DatabaseConnector? idle;
                lock (_poolLock)
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref _isDisposed) != 0, this);
                    _idle.TryPop(out idle);
                }
                if (idle is null)
                {
                    connection = new DatabaseConnector(this, _connectionFactory, _family, database, _passwordKey);
                    try
                    {
                        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                        // An admitted dial may finish after shutdown drained the idle pool.
                        ObjectDisposedException.ThrowIf(Volatile.Read(ref _isDisposed) != 0, this);
                    }
                    catch
                    {
                        await connection.CloseAsync().ConfigureAwait(false);
                        throw;
                    }
                    reused = false;
                    break;
                }
                if (!idle.HasEnded())
                {
                    connection = idle;
                    reused = true;
                    break;
                }
                await idle.CloseAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            ReleaseSlot();
            throw;
        }

        DatabaseConnection result;
        try
        {
            result = CreateConnectionCore() ?? throw new InvalidOperationException(ErrorMessages.ConnectionFactoryReturnedNull);
            result.Attach(connection);
        }
        catch
        {
            // The session is healthy. ReturnAsync owns the slot from here, even on failure.
            await ReturnAsync(connection).ConfigureAwait(false);
            throw;
        }
        DatabaseClientEventSource.Log.ConnectionRented(connection, reused, waitStartTimestamp, waitEndTimestamp);
        return result;
    }

    /// <summary>
    /// Accepts a connection back from a rent: healthy connections go to the idle
    /// stack with their session intact; broken ones close. Always frees the slot.
    /// </summary>
    internal async ValueTask ReturnAsync(DatabaseConnector connection)
    {
        try
        {
            if (Volatile.Read(ref _isDisposed) == 0 && connection.IsOpen &&
                await connection.ResetAsync().ConfigureAwait(false))
            {
                // Written before the push, so a rental of the pooled connection is never traced first.
                DatabaseClientEventSource.Log.ConnectionReturned(connection, pooled: true);
                lock (_poolLock)
                {
                    _idle.Push(connection);
                    if (Volatile.Read(ref _isDisposed) == 0)
                    {
                        return;
                    }
                    // Shutdown can win after the initial check, including from the synchronous
                    // return event. Rent and shutdown cannot pop this connector under this lock.
                    _idle.TryPop(out _);
                }
            }
            else
            {
                DatabaseClientEventSource.Log.ConnectionReturned(connection, pooled: false);
            }
            await connection.CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            ReleaseSlot();
        }
    }

    private void ReleaseSlot()
    {
        lock (_poolLock)
        {
            if (Volatile.Read(ref _isDisposed) == 0)
            {
                _slots.Release();
            }
        }
    }

    /// <summary>
    /// Closes every idle pooled connection. Outstanding rentals close when they are returned.
    /// Pending rents end with <see cref="ObjectDisposedException"/>. Idempotent.
    /// </summary>
    /// <returns>A task that completes when the idle connections are closed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        // Only semaphore waits link this token; no model or transport callback runs here.
        // Cancel before disposing the semaphore, which does not itself complete pending waits.
        _disposeCancellation.Cancel();
        Task waiters;
        lock (_poolLock)
        {
            waiters = _waitingRents == 0 ? Task.CompletedTask :
                (_waitersCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        // Semaphore cancellation unlinks waiters asynchronously. Disposing it before they finish
        // can erase its waiter list and strand a second waiter even though its token was canceled.
        await waiters.ConfigureAwait(false);
        while (true)
        {
            DatabaseConnector? idle;
            lock (_poolLock)
            {
                if (!_idle.TryPop(out idle))
                {
                    _slots.Dispose();
                    _disposeCancellation.Dispose();
                    break;
                }
            }
            await idle.CloseAsync().ConfigureAwait(false);
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Client.DatabaseClient _target;

        public DebugView(global::Assimalign.Cohesion.Database.Client.DatabaseClient value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Client.DatabaseConnectionSettings Settings => _target.Settings;
    }
}
