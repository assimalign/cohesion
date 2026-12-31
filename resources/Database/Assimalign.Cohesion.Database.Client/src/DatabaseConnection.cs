using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Client.Internal;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Client;

/// <summary>
/// One rental lease over an authenticated protocol session bound to a database and an immutable
/// model message family.
/// </summary>
/// <remarks>
/// <para>
/// Each <see cref="DatabaseClient.ConnectAsync(CancellationToken)"/> returns a new lease. Disposing it
/// returns its healthy session to the pool and permanently ends this lease. A stale reference can
/// never use, abort or return a later rental of the session. Repeated disposal or abort awaits the same return.
/// Handshake metadata remains available after disposal. Operations reject a disposed connection.
/// <see cref="IsOpen"/> returns <see langword="false"/> once disposal starts.
/// </para>
/// <para>
/// Connections allow one exchange at a time. Disposal cancels and joins an admitted exchange before
/// returning its session, and an overlapping exchange is rejected before it writes any frame.
/// </para>
/// <para>
/// Pool return rolls back an active or failed transaction using server status. A session
/// that cannot certify a clean state is closed instead of reused (#1540).
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DatabaseConnection")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Client.DatabaseConnection.DebugView))]
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class DatabaseConnection : IAsyncDisposable
{
    // Assigned once before publication. Handshake fields never change during session reuse.
    private DatabaseConnector? _connector;
    private DatabaseConnector Connector => _connector ?? throw new InvalidOperationException(ErrorMessages.ConnectionNotAttached);

    // This is the only lease lock. Admission and disposal are serialized here; no pool lock is
    // acquired while holding it. Cancellation callbacks, exchange I/O and pool return run outside
    // it, and return awaits exchange completion before the connector can enter another lease.
    private readonly object _exchangeLock = new();
    // A failed path or COPY can return the session before the caller closes this object.
    // The return task blocks all later I/O. Only an explicit close skips model telemetry.
    private bool _explicitlyClosed;
    private CancellationTokenSource? _operation;
    private bool _operationCompleting;
    private TaskCompletionSource? _operationCancellationCompletion;
    private TaskCompletionSource? _exchangeCompletion;
    private Task? _returnTask;

    /// <summary>
    /// Initializes an unbound model connection for the client to attach to a session.
    /// </summary>
    protected DatabaseConnection()
    {
    }

    internal void Attach(DatabaseConnector connector)
    {
        if (Interlocked.CompareExchange(ref _connector, connector, null) is not null)
        {
            throw new InvalidOperationException(ErrorMessages.ConnectionAlreadyAttached);
        }
        DatabaseClientEventSource.Log.RentalStarted();
    }

    /// <summary>
    /// Gets the database selected during the handshake.
    /// </summary>
    public string Database => Connector.Database;

    /// <summary>
    /// Gets the authenticated principal.
    /// </summary>
    public string Principal => Connector.Principal;

    /// <summary>
    /// Gets the negotiated protocol version.
    /// </summary>
    public ProtocolVersion ServerVersion => Connector.ServerVersion;

    /// <summary>
    /// Gets the capabilities agreed during startup.
    /// </summary>
    public IReadOnlyList<string> Capabilities => Connector.Capabilities;

    /// <summary>Gets whether this lease is undisposed and its session still reports open.</summary>
    /// <remarks>A complete statement failure preserves health. An unfinished response, transport
    /// failure, cancellation or abort breaks the session. The server can also end a session between
    /// two requests. The next request then fails, with the server's reason when it gave one.
    /// A disposed connection always reports false.</remarks>
    public bool IsOpen
    {
        get
        {
            lock (_exchangeLock)
            {
                return _returnTask is null && _connector is { IsOpen: true };
            }
        }
    }

    /// <summary>
    /// Rejects operations before model events once the caller disposes or aborts the connection.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The connection is disposed.</exception>
    protected void ThrowIfClosed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _explicitlyClosed), this);

    /// <summary>Executes one complete model-owned framed exchange.</summary>
    /// <typeparam name="TResult">The model's result type.</typeparam>
    /// <param name="exchange">The operation, bound to this lease's exact family instance.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The model-owned result.</returns>
    /// <exception cref="ArgumentNullException">The exchange is null.</exception>
    /// <exception cref="ArgumentException">The exchange belongs to another family.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="ObjectDisposedException">The lease is disposed.</exception>
    /// <exception cref="OperationCanceledException">The exchange is canceled, breaking its session.</exception>
    /// <exception cref="DatabaseClientException">The server reports an error or the connection fails.</exception>
    protected async ValueTask<TResult> ExecuteAsync<TResult>(DatabaseProtocolExchange<TResult> exchange,
        CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? operation = null;
        lock (_exchangeLock)
        {
            ObjectDisposedException.ThrowIf(_returnTask is not null, this);
            ArgumentNullException.ThrowIfNull(exchange);
            if (!ReferenceEquals(Connector.Family, exchange.Family))
            {
                throw new ArgumentException(ErrorMessages.ClientExecuteStreamingAsyncArgument, nameof(exchange));
            }
            if (Connector.CanExecute)
            {
                if (_operation is not null)
                {
                    throw new InvalidOperationException(ErrorMessages.DatabaseConnectionExecuteAsyncFailure);
                }
                operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _operation = operation;
                _operationCompleting = false;
                _operationCancellationCompletion = null;
            }
        }
        if (operation is null)
        {
            // Exception creation calls model code. Keep it outside the admission lock.
            throw Connector.Owner.CreateException(ProtocolErrorCode.Internal, ErrorMessages.ConnectionNotOpen);
        }

        try
        {
            return await Connector.ExecuteAsync(exchange, operation.Token).ConfigureAwait(false);
        }
        finally
        {
            Task? cancellationCompletion;
            lock (_exchangeLock)
            {
                // Cleanup and return claim source ownership under the same lock. Once cleanup
                // claims it, return may join this exchange but cannot start cancellation later.
                _operationCompleting = true;
                cancellationCompletion = _operationCancellationCompletion?.Task;
            }
            try
            {
                if (cancellationCompletion is not null)
                {
                    // CancelAsync can queue callbacks after marking the token canceled. Keep
                    // their registrations alive until that dispatch has actually completed.
                    await cancellationCompletion.ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    // Disposing a linked source can join a caller's cancellation callback. That
                    // callback may inspect this lease, so never join it under the lease lock.
                    operation.Dispose();
                }
                finally
                {
                    lock (_exchangeLock)
                    {
                        _operation = null;
                        _operationCompleting = false;
                        _operationCancellationCompletion = null;
                        _exchangeCompletion?.TrySetResult();
                        _exchangeCompletion = null;
                    }
                }
            }
        }
    }

    /// <summary>Starts a bounded download while its framed exchange remains active.</summary>
    /// <param name="exchange">The model operation, bound to this lease's exact family instance.</param>
    /// <param name="cancellationToken">Cancels startup and the returned stream's lifetime.</param>
    /// <returns>A sequential readable stream after the model validates its opening response.</returns>
    /// <exception cref="ArgumentNullException">The exchange is null.</exception>
    /// <exception cref="ArgumentException">The exchange belongs to another family.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="DatabaseClientException">The server rejects the operation or the connection fails.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <exception cref="ObjectDisposedException">The lease is disposed.</exception>
    /// <remarks>Dispose the stream. Failed or abandoned transfers return their broken lease.
    /// Verified completion retains this lease for subsequent operations until connection disposal.
    /// Disposing this connection cancels and joins its active exchange.</remarks>
    protected ValueTask<Stream> ExecuteStreamingAsync(DatabaseStreamingExchange exchange,
        CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        ArgumentNullException.ThrowIfNull(exchange);
        if (!ReferenceEquals(Connector.Family, exchange.Family))
        {
            throw new ArgumentException(ErrorMessages.ClientExecuteStreamingAsyncArgument, nameof(exchange));
        }
        return DatabaseDownloadStream.CreateAsync(this, exchange, cancellationToken);
    }

    internal ValueTask<bool> RunDownloadAsync(DatabaseProtocolExchange<bool> exchange, CancellationToken cancellationToken)
        => ExecuteAsync(exchange, cancellationToken);

    /// <summary>Discards this lease and closes its session instead of pooling it.</summary>
    /// <returns>The noncancellable asynchronous teardown operation.</returns>
    /// <remarks>Cancels and joins an active exchange. On an already-returned lease, awaits the
    /// original return without touching the session. This cannot undo a committed transaction or
    /// establish an unacknowledged command's outcome.</remarks>
    public ValueTask AbortAsync() => ReturnAsync(abort: true);

    /// <summary>Ends this lease, canceling and joining its active exchange before returning its
    /// healthy session to the pool or closing a broken one. Repeated disposal awaits the same return.</summary>
    /// <returns>A task that completes when this lease's session has been returned or closed.</returns>
    public ValueTask DisposeAsync() => ReturnAsync(abort: false);

    /// <summary>
    /// Releases the unusable session of an incomplete exchange after it has ended.
    /// </summary>
    /// <returns>The same teardown task a subsequent disposal or abort will join.</returns>
    /// <remarks>
    /// A model can report a later request as failed until the caller explicitly closes this
    /// object. Exchange admission rejects that request without touching the released session.
    /// </remarks>
    protected ValueTask ReleaseFailedExchangeAsync() => ReturnAsync(abort: true, explicitClose: false);

    private ValueTask ReturnAsync(bool abort, bool explicitClose = true)
    {
        TaskCompletionSource returned;
        CancellationTokenSource? operation;
        TaskCompletionSource? cancellationCompletion;
        Task? exchangeCompletion;
        lock (_exchangeLock)
        {
            if (explicitClose)
            {
                Volatile.Write(ref _explicitlyClosed, true);
            }
            if (_returnTask is not null)
            {
                return new ValueTask(_returnTask);
            }
            var connector = Connector;
            if (abort)
            {
                connector.Invalidate();
            }
            DatabaseClientEventSource.Log.RentalEnded();
            returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _returnTask = returned.Task;
            // Only a return that overlaps an exchange needs a join. Cleanup checks this
            // field under the same lock, including while cancellation callbacks unwind.
            if (_operation is not null)
            {
                _exchangeCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            exchangeCompletion = _exchangeCompletion?.Task;
            operation = null;
            cancellationCompletion = null;
            if (_operation is not null && !_operationCompleting)
            {
                // Publish the join before requesting cancellation outside the lock. Cleanup
                // must keep the source alive until this particular dispatch has finished.
                operation = _operation;
                cancellationCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _operationCancellationCompletion = cancellationCompletion;
            }
        }
        _ = ReturnAfterExchangeAsync(operation, cancellationCompletion, exchangeCompletion, returned);
        return new ValueTask(returned.Task);
    }

    private async Task ReturnAfterExchangeAsync(CancellationTokenSource? operation,
        TaskCompletionSource? cancellationCompletion, Task? completion, TaskCompletionSource returned)
    {
        Exception? failure = null;
        try
        {
            if (operation is not null)
            {
                await operation.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException)
        {
            // Preserve non-faulting teardown if the operation source was already disposed.
        }
        catch (Exception exception)
        {
            // Exchange-owned cancellation callbacks are an open seam. Even a throwing callback
            // cannot skip joining the exchange or returning its pool slot.
            failure = exception;
        }
        finally
        {
            // The marker only joins dispatch; callback failures belong to return, not to the
            // exchange's original result or cancellation exception.
            cancellationCompletion?.TrySetResult();
        }
        try
        {
            if (completion is not null)
            {
                await completion.ConfigureAwait(false);
            }
            await Connector.Owner.ReturnAsync(Connector).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Report teardown failures to every disposer after the pool's finally releases its slot.
            failure = failure is null ? exception : new AggregateException(failure, exception);
        }
        if (failure is null)
        {
            returned.TrySetResult();
        }
        else
        {
            returned.TrySetException(failure);
        }
    }

    private sealed class DebugView
    {
        public DebugView(DatabaseConnection connection)
        {
            Database = connection._connector?.Database;
        }

        public string? Database { get; }
    }
}
