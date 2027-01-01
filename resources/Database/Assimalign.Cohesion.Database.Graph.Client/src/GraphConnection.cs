using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Graph.Client.Internal;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Client;

/// <summary>One authenticated graph connection supporting one active exchange at a time.</summary>
/// <remarks>Value results are materialized. Paths stream until enumeration completes or is disposed.
/// An unfinished path exchange is discarded. ExecuteAsync accepts START TRANSACTION, COMMIT and
/// ROLLBACK on this connection; pool return rolls back an unfinished transaction before reuse.
/// After acquiring the database writer lock, an idle transaction holds it until completion,
/// disconnect, pool return or server IdleTimeout (30 minutes by default).
/// Lists materialize as <c>object?[]</c>; maps as read-only <c>IReadOnlyDictionary&lt;string, object?&gt;</c>.
/// Values permit depth 64, 65,536 total values including the root, and 16 MiB encoded bytes.
/// Pattern property maps remain scalar-only.</remarks>
public sealed class GraphConnection : DatabaseConnection
{
    // The operation names the event source writes: the public members that run a query.
    private const string queryOperation = "Query";
    private const string executeOperation = "Execute";
    private const string queryPathsOperation = "QueryPaths";

    internal GraphConnection()
    {
    }

    /// <summary>Executes a value projection or catalog statement and materializes its rows.</summary>
    /// <param name="statement">The GQL statement.</param>
    /// <param name="parameters">Scalar, list or map bindings for $name and @name. Bare names match case-sensitively; one leading sigil on a map key is ignored.</param>
    /// <param name="cancellationToken">Cancellation token for the exchange.</param>
    /// <returns>The columns, rows, and affected count.</returns>
    /// <exception cref="ArgumentException">The statement is empty.</exception>
    /// <exception cref="ObjectDisposedException">The connection is disposed.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="OperationCanceledException">The exchange is canceled, which marks the connection broken.</exception>
    /// <exception cref="GraphClientException">The server rejected the statement or the exchange failed.</exception>
    public ValueTask<GraphResultSet> QueryAsync(string statement, IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
        => QueryCoreAsync(queryOperation, statement, parameters, cancellationToken);

    /// <summary>Executes a graph mutation and returns its affected entity count.</summary>
    /// <param name="statement">The GQL statement.</param>
    /// <param name="parameters">Scalar, list or map bindings for $name and @name. Bare names match case-sensitively; one leading sigil on a map key is ignored.</param>
    /// <param name="cancellationToken">Cancellation token for the exchange.</param>
    /// <returns>The affected count, or -1 for a row-returning statement.</returns>
    /// <exception cref="ArgumentException">The statement is empty.</exception>
    /// <exception cref="ObjectDisposedException">The connection is disposed.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="OperationCanceledException">The exchange is canceled, which marks the connection broken.</exception>
    /// <exception cref="GraphClientException">The server rejected the statement or the exchange failed.</exception>
    public async ValueTask<long> ExecuteAsync(string statement, IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
        => (await QueryCoreAsync(executeOperation, statement, parameters, cancellationToken).ConfigureAwait(false)).AffectedCount;

    /// <summary>Streams paths selected by a single bound path, node, or relationship variable.</summary>
    /// <param name="statement">A MATCH statement returning one bound path or entity variable.</param>
    /// <param name="parameters">Scalar, list or map bindings for $name and @name. Bare names match case-sensitively; one leading sigil on a map key is ignored.</param>
    /// <param name="cancellationToken">Cancellation token for the full enumeration.</param>
    /// <returns>A path stream retaining node and relationship identities, labels, types, properties, and completion diagnostics.</returns>
    /// <exception cref="ArgumentException">The statement is empty.</exception>
    /// <exception cref="ObjectDisposedException">The connection is disposed.</exception>
    /// <exception cref="InvalidOperationException">Another exchange is active.</exception>
    /// <exception cref="OperationCanceledException">The exchange is canceled, which marks the connection broken.</exception>
    /// <exception cref="GraphClientException">The server rejected the query or the stream failed.
    /// A terminal statement rejection before path output keeps the connection; other stream failures discard it.</exception>
    /// <remarks>Enumerate to completion to verify the server's terminal path count. Disposing an
    /// unfinished enumeration cancels the exchange and prevents reuse of that session. The returned
    /// result exposes completion diagnostics after EOF and permits one enumeration.</remarks>
    public GraphPathResult QueryPathsAsync(string statement,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        var exchange = new GraphPathsExchange(statement, parameters);
        return new GraphPathResult(exchange, QueryPathsCoreAsync(exchange, cancellationToken));
    }

    internal ValueTask<bool> ExecutePathsAsync(GraphPathsExchange exchange, CancellationToken cancellationToken)
        => base.ExecuteAsync(exchange, cancellationToken);

    internal ValueTask ReleaseFailedPathsAsync() => ReleaseFailedExchangeAsync();

    private async IAsyncEnumerable<GraphPath> QueryPathsCoreAsync(GraphPathsExchange exchange,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        long startTimestamp = GraphClientEventSource.Log.GetTimestamp();
        bool startWritten = GraphClientEventSource.Log.QueryStart(this, queryPathsOperation);

        // The start's activity lives in this first MoveNextAsync's execution context: the iterator
        // runs each later MoveNextAsync, and its DisposeAsync, on its caller's context, where the
        // activity is not current. So the end is written in the start's context, captured here
        // only while the start was written, and QueryStop closes the activity QueryStart opened.
        ExecutionContext? startContext = startWritten ? ExecutionContext.Capture() : null;

        // The query's end is written on every path, from the finally: Success once the enumeration
        // reached the server's terminal count; Error, after QueryFailed, for a failed open or read;
        // Cancelled for a cancellation, or for a caller that stopped reading and disposed the
        // enumerator early. An iterator cannot catch around a yield, so the open and each read
        // capture their own failure.
        long paths = 0;
        bool completed = false;
        Exception? failure = null;
        try
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task completion = exchange.RunAsync(this, operation.Token);
            try
            {
                while (true)
                {
                    GraphPath? path;
                    try
                    {
                        path = await exchange.ReadPathAsync(completion, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (GraphClientEventSource.CaptureFailure(exception, out failure))
                    {
                        // Unreachable: the filter records the failure and declines it.
                        throw;
                    }
                    if (path is null) { break; }
                    paths++;
                    yield return path;
                }
                completed = true;
            }
            finally
            {
                // No lease or pool lock is held here. Join all producer I/O before releasing
                // cancellation state or decoded values, including an abandoned enumeration.
                try
                {
                    if (!completed) { await operation.CancelAsync().ConfigureAwait(false); }
                }
                finally
                {
                    // A transport cancellation callback is an open seam and can throw. It must
                    // still be joined before its lease, buffers or cancellation source are released.
                    await completion.ConfigureAwait(false);
                    exchange.ClearPending();
                }
            }
        }
        finally
        {
            string status = completed
                ? GraphClientEventSource.StatusSuccess
                : failure is null or OperationCanceledException ? GraphClientEventSource.StatusCancelled : GraphClientEventSource.StatusError;
            Exception? error = ReferenceEquals(status, GraphClientEventSource.StatusError) ? failure : null;
            if (startContext is null)
            {
                GraphClientEventSource.Log.QueryEnded(this, queryPathsOperation, startWritten, status, error, paths, startTimestamp);
            }
            else
            {
                // Allocates only while the start was written.
                ExecutionContext.Run(
                    startContext,
                    static state => ((PathQueryEnd)state!).Write(),
                    new PathQueryEnd(this, status, error, paths, startTimestamp));
            }
        }
    }

    /// <summary>
    /// Runs a scalar exchange for <see cref="QueryAsync"/> and <see cref="ExecuteAsync"/>, which
    /// differ only in the operation name the event source writes.
    /// </summary>
    private async ValueTask<GraphResultSet> QueryCoreAsync(string operation, string statement,
        IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        var exchange = new GraphExecuteExchange(statement, parameters);
        long startTimestamp = GraphClientEventSource.Log.GetTimestamp();
        bool startWritten = GraphClientEventSource.Log.QueryStart(this, operation);

        // The query's end is written on every path, from the finally: QueryFailed and then
        // QueryStop(Error) for a failure, QueryStop(Cancelled) for a cancellation.
        GraphResultSet? result = null;
        Exception? failure = null;
        try
        {
            return result = await base.ExecuteAsync(exchange, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (GraphClientEventSource.CaptureFailure(exception, out failure))
        {
            // Unreachable: the filter records the failure and declines it.
            throw;
        }
        finally
        {
            GraphClientEventSource.Log.QueryEnded(this, operation, startWritten, failure, result?.Count ?? -1, startTimestamp);
        }
    }

    /// <summary>
    /// The end of a path query whose start was written, carried into the start's execution context
    /// so its <c>QueryStop</c> closes the activity its <c>QueryStart</c> opened.
    /// </summary>
    [global::System.Diagnostics.DebuggerDisplay("PathQueryEnd")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Client.GraphConnection.PathQueryEnd.DebugView))]
    private sealed class PathQueryEnd
    {
        private readonly GraphConnection _connection;
        private readonly string _status;
        private readonly Exception? _failure;
        private readonly long _paths;
        private readonly long _startTimestamp;

        public PathQueryEnd(GraphConnection connection, string status, Exception? failure, long paths, long startTimestamp)
        {
            _connection = connection;
            _status = status;
            _failure = failure;
            _paths = paths;
            _startTimestamp = startTimestamp;
        }

        public void Write()
            => GraphClientEventSource.Log.QueryEnded(_connection, queryPathsOperation, startWritten: true, _status, _failure, _paths, _startTimestamp);

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Graph.Client.GraphConnection.PathQueryEnd value)
            {
                _ = value;
            }
        }
    }
}
