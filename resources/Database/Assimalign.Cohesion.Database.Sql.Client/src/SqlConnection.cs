using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Sql.Client.Internal;

namespace Assimalign.Cohesion.Database.Sql.Client;

/// <summary>
/// One typed SQL connection: executes commands against the bound database and materializes their
/// results as typed row sets or affected counts, and streams table exports.
/// </summary>
/// <remarks>
/// <para>
/// It maps failures onto the SQL error surface, and
/// fires the client's <see cref="SqlClientObserver"/> around every command.
/// </para>
/// <para>
/// Connections are not thread-safe: one command at a time, mirroring the engine-session contract. A
/// connection rented from a <see cref="SqlClient"/> returns to its pool on dispose (with its
/// authenticated session intact when it is still healthy).
/// Pool return rolls back an unfinished explicit transaction and discards logical-session state
/// before reusing its session. Ordinary rollback preserves sequence state.
/// After acquiring the database writer lock, an idle transaction holds it until COMMIT, ROLLBACK,
/// disconnect, pool return or server IdleTimeout (30 minutes by default).
/// </para>
/// <para>
/// Disposal is final for this instance. Repeated disposal or abort joins the original return.
/// </para>
/// </remarks>
public sealed partial class SqlConnection : DatabaseConnection
{
    private readonly SqlClientObserver? _observer;

    internal SqlConnection(SqlClientObserver? observer)
    {
        _observer = observer;
    }

    /// <summary>
    /// Executes a row-returning command and materializes the full result set.
    /// </summary>
    /// <param name="command">The command to execute.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The materialized result set: typed columns, rows and affected count (-1 for SELECT, n for DML RETURNING).</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="command"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the connection is disposed or aborted.</exception>
    /// <exception cref="InvalidOperationException">Thrown when another command is active on the connection.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the command is canceled, which marks the connection broken.</exception>
    /// <exception cref="SqlClientException">Thrown when the server reports an error or the connection breaks mid-exchange.</exception>
    public async ValueTask<SqlResultSet> QueryAsync(SqlCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        SqlProtocolResult result = await ExecuteCoreAsync(command.CommandText, command.Parameters.AsWireParameters(), cancellationToken).ConfigureAwait(false);
        return SqlResultSet.FromProtocolResult(result);
    }

    /// <summary>
    /// Executes a row-returning command from statement text and materializes the
    /// full result set.
    /// </summary>
    /// <param name="commandText">The SQL statement text.</param>
    /// <param name="parameters">Parameter values keyed by bare parameter name, or null when the statement takes none.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The materialized result set: typed columns, rows and affected count (-1 for SELECT, n for DML RETURNING).</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="commandText"/> is null or whitespace.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the connection is disposed or aborted.</exception>
    /// <exception cref="InvalidOperationException">Thrown when another command is active on the connection.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the command is canceled, which marks the connection broken.</exception>
    /// <exception cref="SqlClientException">Thrown when the server reports an error or the connection breaks mid-exchange.</exception>
    public ValueTask<SqlResultSet> QueryAsync(string commandText, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        return QueryCoreAsync(commandText, parameters, cancellationToken);
    }

    /// <summary>
    /// Executes a command and returns its affected count. Any RETURNING rows are received
    /// and buffered before being discarded.
    /// </summary>
    /// <param name="command">The command to execute.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The number of records the command affected.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="command"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the connection is disposed or aborted.</exception>
    /// <exception cref="InvalidOperationException">Thrown when another command is active on the connection.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the command is canceled, which marks the connection broken.</exception>
    /// <exception cref="SqlClientException">Thrown when the server reports an error or the connection breaks mid-exchange.</exception>
    public async ValueTask<long> ExecuteAsync(SqlCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        SqlProtocolResult result = await ExecuteCoreAsync(command.CommandText, command.Parameters.AsWireParameters(), cancellationToken).ConfigureAwait(false);
        return result.AffectedCount;
    }

    /// <summary>
    /// Executes a command from statement text and returns its affected count,
    /// receiving and buffering any RETURNING rows before discarding them.
    /// </summary>
    /// <param name="commandText">The SQL statement text.</param>
    /// <param name="parameters">Parameter values keyed by bare parameter name, or null when the statement takes none.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The number of records the command affected.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="commandText"/> is null or whitespace.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the connection is disposed or aborted.</exception>
    /// <exception cref="InvalidOperationException">Thrown when another command is active on the connection.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the command is canceled, which marks the connection broken.</exception>
    /// <exception cref="SqlClientException">Thrown when the server reports an error or the connection breaks mid-exchange.</exception>
    public async ValueTask<long> ExecuteAsync(string commandText, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);

        SqlProtocolResult result = await ExecuteCoreAsync(commandText, parameters, cancellationToken).ConfigureAwait(false);
        return result.AffectedCount;
    }

    /// <summary>
    /// Executes a command and returns the first column of the first row, or the
    /// type default when the result carries no rows.
    /// </summary>
    /// <typeparam name="T">The expected scalar type.</typeparam>
    /// <param name="command">The command to execute.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The first column of the first row cast to <typeparamref name="T"/>, or default.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="command"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the connection is disposed or aborted.</exception>
    /// <exception cref="InvalidOperationException">Thrown when another command is active on the connection.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the command is canceled, which marks the connection broken.</exception>
    /// <exception cref="SqlClientException">Thrown when the server reports an error, the connection breaks, or the value cannot be cast to <typeparamref name="T"/>.</exception>
    public async ValueTask<T?> ExecuteScalarAsync<T>(SqlCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        SqlProtocolResult result = await ExecuteCoreAsync(command.CommandText, command.Parameters.AsWireParameters(), cancellationToken).ConfigureAwait(false);

        if (result.Rows.Count == 0 || result.Columns.Count == 0)
        {
            return default;
        }

        SqlResultSet set = SqlResultSet.FromProtocolResult(result);
        SqlRow row = set[0];
        return row.IsNull(0) ? default : row.GetFieldValue<T>(0);
    }

    private async ValueTask<SqlResultSet> QueryCoreAsync(string commandText, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
    {
        SqlProtocolResult result = await ExecuteCoreAsync(commandText, parameters, cancellationToken).ConfigureAwait(false);
        return SqlResultSet.FromProtocolResult(result);
    }

    /// <summary>
    /// Runs a SQL exchange and reports its outcome to the event source and observer.
    /// </summary>
    private async ValueTask<SqlProtocolResult> ExecuteCoreAsync(string commandText, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken)
    {
        ThrowIfClosed();

        int parameterCount = parameters?.Count ?? 0;
        NotifyExecuting(commandText, parameterCount);

        long startTimestamp = Stopwatch.GetTimestamp();
        bool startWritten = SqlClientEventSource.Log.CommandStart(this, parameterCount);

        // The command's end is written on every path, from the finally, before the observer hears
        // of it: CommandFailed and then CommandStop(Error) for a failure, CommandStop(Cancelled)
        // for a cancellation, CommandStop(Success) for a result.
        SqlProtocolResult? result = null;
        bool executing = false;
        Exception? failure = null;
        try
        {
            var exchange = new SqlExecuteExchange(commandText, parameters);
            executing = true;
            result = await base.ExecuteAsync(exchange, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SqlClientEventSource.CaptureFailure(exception, out failure))
        {
            // Unreachable: the filter records the failure and declines it.
            throw;
        }
        finally
        {
            SqlClientEventSource.Log.CommandEnded(this, startWritten, failure, result?.Rows.Count ?? -1, result?.AffectedCount ?? -1, startTimestamp);
            if (executing && failure is SqlClientException error)
            {
                NotifyFailed(commandText, error, Stopwatch.GetElapsedTime(startTimestamp));
            }
        }

        NotifyExecuted(commandText, result!.Rows.Count, result.AffectedCount, Stopwatch.GetElapsedTime(startTimestamp));
        return result;
    }

    private void NotifyExecuting(string commandText, int parameterCount)
    {
        if (_observer is null)
        {
            return;
        }

        try
        {
            _observer.OnExecuting(commandText, parameterCount);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A telemetry observer must never fault the command it is observing.
            SqlClientEventSource.Log.ObserverFailed(this, nameof(SqlClientObserver.OnExecuting), exception);
        }
    }

    private void NotifyExecuted(string commandText, long rowCount, long affectedCount, TimeSpan elapsed)
    {
        if (_observer is null)
        {
            return;
        }

        try
        {
            _observer.OnExecuted(commandText, rowCount, affectedCount, elapsed);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A telemetry observer must never fault the command it is observing.
            SqlClientEventSource.Log.ObserverFailed(this, nameof(SqlClientObserver.OnExecuted), exception);
        }
    }

    private void NotifyFailed(string commandText, SqlClientException exception, TimeSpan elapsed)
    {
        if (_observer is null)
        {
            return;
        }

        try
        {
            _observer.OnFailed(commandText, exception, elapsed);
        }
        catch (Exception observerException) when (observerException is not OutOfMemoryException)
        {
            // A telemetry observer must never mask the original failure.
            SqlClientEventSource.Log.ObserverFailed(this, nameof(SqlClientObserver.OnFailed), observerException);
        }
    }
}
