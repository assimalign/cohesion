using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The rows that a group collects before it reads the first one. The groups can need the memory
/// of a large input. So a row gives its memory back when the next one is read, and when a
/// reservation of the statement does not fit, the rows that are left go to a file.
/// </summary>
[DebuggerDisplay("SQL collected input")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlCollectedInput
{
    // About what a reader of the file takes for rows of ordinary width.
    private const long readerBytes = 2 * StorageTempSpace.PageSize;

    private readonly SqlMaterializedResultSet _source;
    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private readonly SqlDatabaseSession? _fileOwner;
    private readonly CancellationToken _cancellationToken;
    private SqlSelectMemory _memory;
    private SqlSpilledResultSet? _rest;
    private Exception? _failure;
    private long _bytes;
    private int _read;

    /// <summary>
    /// Takes over the rows and the memory that is reserved for them.
    /// </summary>
    /// <param name="source">The collected rows.</param>
    /// <param name="bytes">The bytes reserved for the rows. The caller keeps none of them.</param>
    /// <param name="metrics">The statement's metrics, which count its memory.</param>
    /// <param name="budget">The memory that the statement may take.</param>
    /// <param name="fileOwner">The session whose file can take the rows, or null when they stay in memory.</param>
    /// <param name="cancellationToken">The statement's cancellation token.</param>
    internal SqlCollectedInput(SqlMaterializedResultSet source, ref long bytes, SqlStatementMetrics metrics,
        long budget, SqlDatabaseSession? fileOwner, CancellationToken cancellationToken)
    {
        _source = source;
        _metrics = metrics;
        _budget = budget;
        _fileOwner = fileOwner;
        _cancellationToken = cancellationToken;
        foreach (var row in source.Rows) { _memory.AddRow(row); }
        _bytes = bytes;
        bytes = 0;
        if (fileOwner is not null) { metrics.BeginSpill().CollectedInput = this; }
    }

    /// <summary>
    /// Reads each row once.
    /// </summary>
    /// <param name="cancellationToken">A token that ends the reading.</param>
    /// <returns>The rows in their order.</returns>
    internal async IAsyncEnumerable<DatabaseRow> GetRowsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (TryRead(out var values))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new SqlMaterializedRow(values);
        }
        if (_rest is null) { yield break; }
        await foreach (var row in _rest.GetRowsAsync(cancellationToken).ConfigureAwait(false)) { yield return row; }
    }

    // The row before is no longer needed when the next one is read.
    private bool TryRead([NotNullWhen(true)] out object?[]? row)
    {
        if (_failure is not null) { throw _failure; }
        if (_read > 0)
        {
            long bytes = _memory.RemoveRow(_source.Rows[_read - 1]);
            _source.ClearRow(_read - 1);
            _metrics.ReleasePlainSelectMemory(bytes);
            _bytes -= bytes;
        }
        row = _read < _source.Rows.Count ? _source.Rows[_read++] : null;
        return row is not null;
    }

    /// <summary>
    /// Makes room for a reservation that does not fit.
    /// </summary>
    internal void Yield()
    {
        if (_read < _source.Rows.Count && _bytes > readerBytes) { MoveToFile(); }
    }

    private void MoveToFile()
    {
        _source.RemoveRows(_read);
        _read = 0;
        _metrics.BeginInternalResult();
        try
        {
            _rest = SqlOutputSpool.SpillMaterialized(_source, _metrics, _budget, _fileOwner!, ref _bytes, _cancellationToken);
            _bytes = _rest.ReserveReader(_metrics, _budget, converting: true);
        }
        catch (Exception failure)
        {
            // Some of the rows are gone. An operator that survives its own refusal must not read on.
            _failure = SqlOperatorSpillRefusal.IsTemporary(_metrics, failure)
                ? SqlOperatorSpillRefusal.Preserve(_metrics, failure, _budget) : failure;
            if (ReferenceEquals(_failure, failure)) { throw; }
            throw _failure;
        }
        finally { _metrics.EndInternalResult(); }
    }

    /// <summary>
    /// Gives the memory and the file back.
    /// </summary>
    /// <param name="initiatingFailure">The failure that ended the reading, or null.</param>
    internal void Dispose(Exception? initiatingFailure = null)
    {
        if (_metrics.Spill is { } spill && ReferenceEquals(spill.CollectedInput, this)) { spill.CollectedInput = null; }
        _source.ClearRows();
        _read = 0;
        _metrics.ReleasePlainSelectMemory(_bytes);
        _bytes = 0;
        if (initiatingFailure is null) { _rest?.Dispose(); }
        else { _rest?.DisposeAfterFailure(initiatingFailure); }
    }

    private sealed class DebugView
    {
        public DebugView(SqlCollectedInput value)
        {
            _ = value;
        }
    }
}
