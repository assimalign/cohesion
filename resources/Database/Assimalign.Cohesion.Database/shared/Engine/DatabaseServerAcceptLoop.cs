using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;

// Deviates from the namespace-matches-assembly rule: shared engine code retains its owning namespace.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// Accepts the connections of one running model server, and ends that work in two phases.
/// </summary>
/// <remarks>
/// The soft stop ends the accept loop and cancels idle and handshake reads, so sessions close at
/// the next frame boundary. The hard abort cancels running executions and tears connections down.
/// The loop ends in one of two ways: a stop asked for it, or accepting failed. A listener retries
/// what it can recover from itself, so whatever escapes it is final and reaches the server at once.
/// </remarks>
internal sealed class DatabaseServerAcceptLoop
{
    private readonly IDuplexConnectionListener _listener;
    private readonly Func<IDuplexConnection, CancellationToken, CancellationToken, ValueTask> _serve;
    private readonly Action<Exception> _fail;
    private readonly CancellationTokenSource _softStop = new();
    private readonly CancellationTokenSource _hardAbort = new();
    private readonly Task _accepting;

    /// <summary>
    /// Starts accepting on a bound listener.
    /// </summary>
    /// <param name="listener">The bound listener. The server keeps owning it.</param>
    /// <param name="serve">
    /// Takes over one accepted connection. Receives the soft-stop and the hard-abort token. The
    /// next accept waits for it, so it only starts the connection's work.
    /// </param>
    /// <param name="fail">Receives the failure that ended the loop without a stop, once.</param>
    internal DatabaseServerAcceptLoop(
        IDuplexConnectionListener listener,
        Func<IDuplexConnection, CancellationToken, CancellationToken, ValueTask> serve,
        Action<Exception> fail)
    {
        _listener = listener;
        _serve = serve;
        _fail = fail;
        _accepting = AcceptAsync();
    }

    /// <summary>
    /// Ends the loop and waits for the accepted connections. Call once.
    /// </summary>
    /// <param name="getWork">
    /// Gets the completion of every accepted connection. Read once, after the loop ended, so no
    /// later connection is missed. No completion may fail.
    /// </param>
    /// <param name="abort">Tears down what still runs when the drain time is over.</param>
    /// <param name="drainOpens">
    /// Waits for the database opens that the logins started. Called after the last connection ended,
    /// so no login can start another one, and while the soft-stop token is still usable.
    /// </param>
    /// <param name="drainTimeout">How long the accepted connections may take to end by themselves.</param>
    /// <param name="cancellationToken">Ends the drain time early.</param>
    /// <returns>A task that completes once every accepted connection and every open ended.</returns>
    internal async Task StopAsync(
        Func<IEnumerable<Task>> getWork,
        Action abort,
        Func<Task> drainOpens,
        TimeSpan drainTimeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Order: root lifecycle gate -> join accept -> join pumps and rejections.
            // Pumps and rejection cleanup never acquire the lifecycle gate.
            _softStop.Cancel();
            await _accepting.ConfigureAwait(false);

            Task drain = Task.WhenAll(getWork());
            Task lapsed = Task.Delay(drainTimeout, cancellationToken);
            if (await Task.WhenAny(drain, lapsed).ConfigureAwait(false) != drain)
            {
                _hardAbort.Cancel();
                abort();
            }

            await drain.ConfigureAwait(false);
            await drainOpens().ConfigureAwait(false);
        }
        finally
        {
            _softStop.Dispose();
            _hardAbort.Dispose();
        }
    }

    // Never faults: the server hears of a failure when it happens, not when the stop joins the loop.
    private async Task AcceptAsync()
    {
        CancellationToken softStop = _softStop.Token;
        CancellationToken hardAbort = _hardAbort.Token;
        try
        {
            while (!softStop.IsCancellationRequested)
            {
                IDuplexConnection connection = await _listener.AcceptAsync(softStop).ConfigureAwait(false);
                await _serve(connection, softStop, hardAbort).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (softStop.IsCancellationRequested
            && exception is OperationCanceledException or ConnectionAbortedException)
        {
            // The accept observed the stop.
        }
        catch (Exception exception)
        {
            // A cancellation or an aborted accept that nobody asked for is a failure as well:
            // someone released the listener under the running server.
            _fail(exception);
        }
    }
}
