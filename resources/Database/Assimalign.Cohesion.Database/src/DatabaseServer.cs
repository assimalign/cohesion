using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Internal;

namespace Assimalign.Cohesion.Database;

/// <summary>
/// The base of every database server: the network front-end for one engine, which accepts
/// connections, authenticates sessions and pumps protocol frames into engine sessions.
/// </summary>
/// <remarks>
/// <para>
/// Servers are <b>per-model</b>: each fronts exactly one engine (<see cref="Engine"/>), fixed by
/// the protected constructor, and each model implements its wire machinery inside its own
/// package. "Running" lives here, not on the engine: an engine is a data machine, and the server
/// is the thing that starts and stops.
/// </para>
/// <para>
/// <b>The lifecycle is one state machine the base owns</b>, as the Sql, KeyValuePair and Graph
/// servers each carried it before the bases (Blob's differs on one path: a start it refused because
/// its engine was not running left it inert): a server is created inert; <see cref="StartAsync"/>
/// starts it once (a second start while it runs returns), and a start that fails leaves it stopped
/// for good, so a leaf releases what it owns before a refusal it throws from its start core;
/// <see cref="StopAsync"/> is terminal and idempotent, and stops a server that never started as
/// well, so the leaf releases what it owns either way; a start after a stop throws
/// <see cref="ObjectDisposedException"/>. One gate serializes start and stop.
/// <see cref="DisposeAsync"/> stops the server.
/// </para>
/// <para>
/// <b>A listener that fails under a running server is final.</b> The leaf reports it once through
/// <see cref="ReportListenerFailure"/>: <see cref="Fault"/> carries it from then on, and the
/// <c>Assimalign.Cohesion.Database</c> event source writes it. The accepted sessions keep running,
/// and nothing restarts the listener. <see cref="StopAsync"/> ends the sessions as every stop does
/// and then throws the failure.
/// </para>
/// <para>
/// <b>Shape (concrete-types plan, phase 3, #1259).</b> <see cref="StartAsync"/> and
/// <see cref="StopAsync"/> are non-virtual over <see cref="StartCoreAsync"/> and
/// <see cref="StopCoreAsync"/>; <see cref="Sessions"/> is the one abstract public member, state the
/// leaf owns, which a leaf may override covariantly. A leaf re-exposes its typed engine with a
/// <c>new</c> property over a typed field of its own. The leaves live in the model assemblies, so
/// the constructor is <c>protected</c>. The engine and the sessions the server context carried
/// before the bases are <see cref="Engine"/> and <see cref="Sessions"/> (phase 6, #1262).
/// </para>
/// </remarks>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class DatabaseServer : IAsyncDisposable
{
    private const int created = 0;
    private const int running = 1;
    private const int stopped = 2;

    private readonly DatabaseEngine _engine;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private EndPoint? _endPoint;
    private Exception? _fault;
    private int _lifecycle = created;

    /// <summary>
    /// Initializes a new, inert server over the engine it fronts.
    /// </summary>
    /// <param name="engine">The engine the server fronts; the composition root owns it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="engine"/> is null.</exception>
    protected DatabaseServer(DatabaseEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
    }

    /// <summary>
    /// Gets the engine this server fronts.
    /// </summary>
    public DatabaseEngine Engine => _engine;

    /// <summary>
    /// Gets the local address bound by the server's listener, or <see langword="null"/> until it binds.
    /// </summary>
    /// <remarks>
    /// The server records the address before it starts accepting connections. This includes the
    /// assigned port when the listener requested port zero. The address remains available after stop.
    /// </remarks>
    public EndPoint? EndPoint => Volatile.Read(ref _endPoint);

    /// <summary>
    /// Gets the failure that ended the server's listener, or <see langword="null"/> while no
    /// listener failure is known.
    /// </summary>
    /// <remarks>
    /// A server with a fault accepts no further connection, and its accepted sessions keep running.
    /// The value never changes back: compose a fresh server and listener to accept again. It stays
    /// readable after the stop.
    /// </remarks>
    public Exception? Fault => Volatile.Read(ref _fault);

    /// <summary>
    /// Gets a point-in-time snapshot of the sessions currently active on this server. Never null;
    /// empty while no session is active (rule 9 of <c>database-area.md</c>).
    /// </summary>
    public abstract IReadOnlyCollection<DatabaseServerSession> Sessions { get; }

    /// <summary>
    /// Gets whether the server is running: started, and not yet stopped.
    /// </summary>
    protected bool IsRunning => Volatile.Read(ref _lifecycle) == running;

    /// <summary>
    /// Starts accepting connections. A start while the server runs returns at once; a start that
    /// fails leaves the server stopped for good.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the start.</param>
    /// <returns>A task that completes once the server is accepting.</returns>
    /// <exception cref="DatabaseException">The listener needs an explicit authenticator (CK07103)
    /// or, for passwords, TLS (CK07109), or it reports only a file handle after binding (CK07105).</exception>
    /// <exception cref="ObjectDisposedException">The server was stopped, or a start of it failed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the start began.</exception>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int lifecycle = Volatile.Read(ref _lifecycle);
            ObjectDisposedException.ThrowIf(lifecycle == stopped, this);
            if (lifecycle == running)
            {
                return;
            }

            try
            {
                await StartCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // A failed start is terminal: the leaf released what the start acquired, and a
                // later stop has nothing left to do.
                Volatile.Write(ref _lifecycle, stopped);

                // A canceled start is not a failure, as for every other failure event of the
                // source: a host stopped during its startup reports no error per server.
                if (exception is not OperationCanceledException)
                {
                    DatabaseEventSource.Log.ServerStartFailed(this, exception);
                }

                throw;
            }

            Volatile.Write(ref _lifecycle, running);
            DatabaseEventSource.Log.ServerStarted(this);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Stops accepting connections and drains the active sessions gracefully, within the leaf's
    /// drain budget. Terminal and idempotent: a stopped server stays stopped, and a later stop
    /// returns at once.
    /// </summary>
    /// <remarks>
    /// A server whose listener failed (<see cref="Fault"/>) stops completely, and the stop that did
    /// it throws the failure.
    /// </remarks>
    /// <param name="cancellationToken">Bounds the drain.</param>
    /// <returns>A task that completes once the drain has finished.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the stop began.</exception>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int lifecycle = Volatile.Read(ref _lifecycle);
            if (lifecycle == stopped)
            {
                return;
            }

            Volatile.Write(ref _lifecycle, stopped);

            // Only a server that ran reports its stop; one that never started releases its listener
            // silently.
            long started = lifecycle == running
                ? DatabaseEventSource.Log.StartTimer(EventLevel.Informational, EventKeywords.None)
                : 0;
            try
            {
                await StopCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // The server is stopped either way, also when the release of its listener failed.
                DatabaseEventSource.Log.ServerStopped(this, started);
            }

            if (Fault is { } fault)
            {
                ExceptionDispatchInfo.Throw(fault);
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Stops the server (<see cref="StopAsync"/>).
    /// </summary>
    /// <returns>A task that completes once the server is stopped.</returns>
    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>
    /// Records the local address bound by the listener.
    /// </summary>
    /// <param name="endPoint">The listener's actual bound address.</param>
    /// <remarks>
    /// Call once in <see cref="StartCoreAsync"/> immediately after the listener binds successfully
    /// and before starting the accept loop.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="endPoint"/> is null.</exception>
    /// <exception cref="DatabaseException">The listener still reports a file handle after binding (CK07105).</exception>
    /// <exception cref="InvalidOperationException">The bound address was already recorded.</exception>
    protected void SetEndPoint(EndPoint endPoint)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        if (endPoint is FileHandleEndPoint)
        {
            string model = _engine.Model switch
            {
                EngineModel.Sql => "SQL",
                EngineModel.Document => "Documents",
                _ => _engine.Model.ToString(),
            };
            throw DatabaseException.CreateRootFailure("CK07105",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ServerSocketAddressUnknown, model, _engine.Name));
        }

        if (Interlocked.CompareExchange(ref _endPoint, endPoint, null) is not null)
        {
            throw new InvalidOperationException(ErrorMessages.ServerEndPointAlreadySet);
        }
    }

    /// <summary>
    /// Records that the listener failed while the server ran, so the server accepts no further
    /// connection.
    /// </summary>
    /// <param name="exception">The failure that ended the listener.</param>
    /// <remarks>
    /// The leaf calls it when its accept loop ends without a stop, and keeps its sessions running.
    /// The first failure is kept as <see cref="Fault"/> and written as an event; a later one is
    /// ignored. A listener that ended with a cancellation nobody requested was released by someone
    /// else, and is recorded as a <see cref="ConnectionAbortedException"/>: the stop that throws the
    /// failure must not look canceled.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is null.</exception>
    protected void ReportListenerFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is OperationCanceledException)
        {
            exception = new ConnectionAbortedException(ErrorMessages.ServerListenerReleased, exception);
        }

        if (Interlocked.CompareExchange(ref _fault, exception, null) is null)
        {
            DatabaseEventSource.Log.ServerListenerFailed(this, exception);
        }
    }

    /// <summary>
    /// Binds the leaf's listener and starts accepting. Called once, under the lifecycle gate, on an
    /// inert server. A start that throws leaves the server stopped, so the leaf releases what it
    /// acquired before it rethrows.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the start.</param>
    /// <returns>A task that completes once the server is accepting.</returns>
    protected abstract Task StartCoreAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Stops accepting, drains the sessions and releases the listener. Called once, under the
    /// lifecycle gate, whether or not the server started (a server that never started releases its
    /// listener all the same); <see cref="IsRunning"/> is already false.
    /// </summary>
    /// <param name="cancellationToken">Bounds the drain.</param>
    /// <returns>A task that completes once the drain has finished.</returns>
    protected abstract Task StopCoreAsync(CancellationToken cancellationToken);
}
