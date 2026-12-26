using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Graph.Internal;

namespace Assimalign.Cohesion.Database.Graph;

/// <summary>
/// Serves database-scoped graph statements and matched paths over the shared database protocol,
/// as a sealed leaf of the area root's <see cref="DatabaseServer"/> base.
/// </summary>
/// <remarks>
/// <para>
/// Execute serves scalar MATCH projections, graph mutations, and the existing catalog SHOW
/// surface. ExecutePaths serves read-only MATCH projections of nodes, relationships, and paths.
/// Explicit wire transaction control remains unsupported; each statement uses the engine's
/// automatic transaction. The reserved Transaction frame is rejected as a protocol violation.
/// This model owns its server machinery, following the SQL and Key-Value server design.
/// </para>
/// <para>
/// <b>The lifecycle is the base's</b> (concrete-types plan, phase 4, #1260), the one this server
/// carried before: the server is created inert; <see cref="DatabaseServer.StartAsync"/> binds the
/// configured listener before it begins accepting, and a bind that fails disposes the listener and
/// leaves the server stopped for good; <see cref="DatabaseServer.StopAsync"/> drains sessions
/// within <see cref="GraphDatabaseServerOptions.ShutdownDrainTimeout"/> before aborting remaining
/// work and releasing the listener, and releases it as well for a server that never started. Stop
/// is terminal. The composition root retains ownership of the engine; the server owns the listener
/// after startup is attempted.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("GraphDatabaseServer")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.GraphDatabaseServer.DebugView))]
public sealed class GraphDatabaseServer : DatabaseServer
{
    private readonly GraphDatabaseEngine _engine;
    private readonly GraphDatabaseServerOptions _options;
    private readonly IDuplexConnectionListener _listener;
    private readonly DatabaseAuthenticator _authenticator;
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _rejections = new();
    private readonly ConcurrentDictionary<Guid, GraphDatabaseServerSession> _sessions = new();

    // Soft stop ends the accept loop and cancels idle/handshake reads so sessions
    // close at the next frame boundary; hard abort cancels in-flight executions
    // and tears connections down. StopCoreAsync escalates from the first to the
    // second when the drain budget lapses.
    private CancellationTokenSource? _softStopSource;
    private CancellationTokenSource? _hardAbortSource;
    private Task? _acceptTask;

    private GraphDatabaseServer(GraphDatabaseEngine engine, GraphDatabaseServerOptions options)
        : base(engine)
    {
        // The server keeps a copy, checked here, as the engine keeps a copy of its options (B3 of
        // the engine extensibility design): the sessions read the limits and timeouts live.
        options = options.Snapshot();
        options.ValidateFor(engine.Name);

        _engine = engine;
        _options = options;
        _listener = options.Listener!;
        _authenticator = options.Authenticator ?? DatabaseAuthenticator.AllowAll;
        Opens = new DatabaseServerOpens<GraphDatabase>(engine);
    }

    /// <summary>
    /// Gets the Graph engine this server fronts.
    /// </summary>
    public new GraphDatabaseEngine Engine => _engine;

    /// <summary>
    /// Gets the server's own copy of the options it was created with, as
    /// <see cref="GraphDatabaseEngine.EngineOptions"/> exposes the engine's.
    /// </summary>
    internal GraphDatabaseServerOptions ServerOptions => _options;

    /// <summary>
    /// Gets the databases this server opens for its logins.
    /// </summary>
    internal DatabaseServerOpens<GraphDatabase> Opens { get; }

    // Tests can pause after publication and before the pump takes its first step.
    internal Func<GraphDatabaseServerSession, Task>? BeforeSessionPump { get; set; }

    // The role of every accepted identity: a database stores no principals that would give
    // another one. Tests set a lower role.
    internal DatabaseRole AcceptedRole { get; set; } = DatabaseRole.Owner;

    /// <inheritdoc />
    public override IReadOnlyCollection<DatabaseServerSession> Sessions => [.. _sessions.Values];

    /// <summary>
    /// Creates a Graph database server over the given engine and options. The server
    /// is inert until <see cref="DatabaseServer.StartAsync"/> is called.
    /// </summary>
    /// <param name="engine">The Graph engine the server fronts. The composition root owns and disposes the engine.</param>
    /// <param name="options">
    /// The composition options, including a listener.
    /// The server keeps a copy, so a later change to this object does not reach it.
    /// </param>
    /// <returns>The server.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="engine"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The drain timeout or peer-close linger is not positive and finite within the runtime timer range.</exception>
    /// <exception cref="ArgumentException">Thrown when the options carry no listener or a non-positive session limit.</exception>
    /// <exception cref="DatabaseException">A non-loopback TCP listener has no authenticator (CK07103).</exception>
    public static GraphDatabaseServer Create(GraphDatabaseEngine engine, GraphDatabaseServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);

        return new GraphDatabaseServer(engine, options);
    }

    /// <inheritdoc />
    protected override async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        var softStopSource = new CancellationTokenSource();
        var hardAbortSource = new CancellationTokenSource();

        try
        {
            // The address can change before bind. An inherited socket reveals its address only after bind.
            _options.ValidateFor(_engine.Name);
            await _listener.BindAsync(cancellationToken).ConfigureAwait(false);
            _options.ValidateFor(_engine.Name);
            SetEndPoint(_listener.EndPoint);
        }
        catch (Exception)
        {
            // This is an ownership boundary: every bind failure, including a
            // catastrophic one after endpoint acquisition, must attempt the
            // server's terminal listener cleanup before propagating. The base
            // leaves the server stopped, so a later stop has nothing to release.
            softStopSource.Dispose();
            hardAbortSource.Dispose();
            try
            {
                await _listener.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Preserve the bind failure that made startup fail. Listener cleanup is still
                // attempted here and StopAsync remains idempotent after this terminal state.
            }

            throw;
        }

        _softStopSource = softStopSource;
        _hardAbortSource = hardAbortSource;
        _acceptTask = AcceptLoopAsync(_softStopSource.Token, _hardAbortSource.Token);
    }

    /// <inheritdoc />
    protected override async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_acceptTask is not null)
            {
                _softStopSource!.Cancel();

                try
                {
                    await _acceptTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The accept loop observed the stop signal mid-accept.
                }

                // Order: root lifecycle gate -> join accept -> join pumps and rejections.
                // Pumps and rejection cleanup never acquire the lifecycle gate.
                // Graceful drain: session pumps never fault (they own their
                // errors), so awaiting their completions cannot throw.
                Task drain = Task.WhenAll(_sessions.Values.Select(session => session.Completion).Concat(_rejections.Values.Select(completion => completion.Task)).ToArray());
                Task lapsed = Task.Delay(_options.ShutdownDrainTimeout, cancellationToken);

                if (await Task.WhenAny(drain, lapsed).ConfigureAwait(false) != drain)
                {
                    _hardAbortSource!.Cancel();

                    int aborted = 0;
                    foreach (GraphDatabaseServerSession session in _sessions.Values)
                    {
                        session.Abort();
                        aborted++;
                    }

                    GraphDatabaseEventSource.Log.SessionsAborted(_engine, aborted, _options.ShutdownDrainTimeout);
                }

                await drain.ConfigureAwait(false);

                // The stop signal has canceled every open that still runs. An open that is past the
                // point where it can end early is waited for, as the engine's disposal waits for it.
                await Opens.DrainAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            // Listener release follows accept-loop and session drain so no
            // live server work can race the terminal transport disposal.
            try
            {
                await _listener.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _softStopSource?.Dispose();
                _hardAbortSource?.Dispose();
                _softStopSource = null;
                _hardAbortSource = null;
                _acceptTask = null;
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken softStop, CancellationToken hardAbort)
    {
        while (!softStop.IsCancellationRequested)
        {
            IDuplexConnection connection;

            try
            {
                connection = await _listener.AcceptAsync(softStop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ConnectionAbortedException)
            {
                // The listener was released while shutdown was ending the accept loop.
                break;
            }

            int activeSessions = _sessions.Count;
            if (activeSessions >= _options.MaxSessions)
            {
                GraphDatabaseEventSource.Log.SessionRejected(_engine, GraphDatabaseEventSource.RejectReason.SessionLimit, activeSessions, _options.MaxSessions);
                Guid rejectionId = Guid.NewGuid();
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // Register before starting I/O; stop joins these after the accept loop exits.
                _rejections.TryAdd(rejectionId, completion);
                _ = RejectAsync(connection, rejectionId, completion, hardAbort);
                continue;
            }

            var session = new GraphDatabaseServerSession(this, connection, _options, _engine, _authenticator);
            await session.StartAsync(activeSessions + 1, softStop, hardAbort).ConfigureAwait(false);
        }
    }

    internal bool TryRegisterSession(GraphDatabaseServerSession session, int activeSessions)
    {
        if (!_sessions.TryAdd(session.Id, session)) { return false; }

        // OnSessionCompleted balances the gauge only for the session we added.
        GraphDatabaseEventSource.Log.SessionAccepted(_engine, session, activeSessions);
        return true;
    }

    /// <summary>
    /// Rejects an over-limit connection with an <see cref="ProtocolErrorCode.Unavailable"/>
    /// error frame; the connection never becomes a session.
    /// </summary>
    internal async Task RejectAsync(IDuplexConnection connection, Guid id, TaskCompletionSource completion, CancellationToken hardAbort)
    {
        CancellationTokenSource? deadline = null;
        CancellationTokenRegistration abort = default;
        int abortRequested = 0;
        void AbortConnection()
        {
            // Cancellation can resume cooperative I/O inline before this callback runs.
            // Claim once before entering the transport; cleanup also calls this on expiry.
            if (Interlocked.Exchange(ref abortRequested, 1) != 0) { return; }
            try { connection.Abort(); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
        }
        try
        {
            deadline = CancellationTokenSource.CreateLinkedTokenSource(hardAbort, connection.ConnectionClosed);
            abort = deadline.Token.Register(AbortConnection);
            deadline.CancelAfter(_options.ShutdownDrainTimeout);
            var stream = connection.AsStream();
            await using var writer = ProtocolFrameWriter.Create(stream, leaveOpen: true);
            var error = new ProtocolErrorMessage(ProtocolErrorCode.Unavailable, "The server is at its session limit.");

            await writer.WriteFrameAsync(new ProtocolFrame(ProtocolMessageType.Error, error.Encode()), deadline.Token).ConfigureAwait(false);
            await writer.FlushAsync(deadline.Token).ConfigureAwait(false);
            // Complete output before disposal can abort the send pump. One deadline covers
            // write, flush, completion and peer drain; its callback releases tokenless I/O.
            await connection.Output.CompleteAsync().ConfigureAwait(false);
            using var linger = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            linger.CancelAfter(_options.TerminalDrainLinger);
            while (true)
            {
                ReadResult result = await connection.Input.ReadAsync(linger.Token).ConfigureAwait(false);
                connection.Input.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted || result.IsCanceled) { break; }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Best effort: the peer may already be gone; rejection never faults the accept loop.
        }
        finally
        {
            if (deadline?.IsCancellationRequested == true) { AbortConnection(); }
            // Join cancellation callbacks before releasing the transport they can abort.
            await abort.DisposeAsync().ConfigureAwait(false);
            deadline?.Dispose();
            try { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
            finally
            {
                completion.TrySetResult();
                _rejections.TryRemove(id, out _);
            }
        }
    }

    internal void OnSessionCompleted(GraphDatabaseServerSession session)
    {
        if (_sessions.TryRemove(new KeyValuePair<Guid, GraphDatabaseServerSession>(session.Id, session)))
        {
            GraphDatabaseEventSource.Log.SessionClosed(session, session.CloseReason, session.AcceptedTimestamp);
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Graph.GraphDatabaseServer _target;

        public DebugView(global::Assimalign.Cohesion.Database.Graph.GraphDatabaseServer value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Graph.GraphDatabaseEngine Engine => _target.Engine;
    }
}
