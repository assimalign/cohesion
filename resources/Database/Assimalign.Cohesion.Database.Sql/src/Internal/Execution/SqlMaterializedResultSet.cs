using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A materialized result set: typed columns and fully-evaluated output rows.
/// SELECT filters, projects and selects bounded windows during execution, but
/// completes before delivery so statement resources never escape into enumeration.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlMaterializedResultSet")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlMaterializedResultSet.DebugView))]
internal sealed class SqlMaterializedResultSet : DatabaseResultSet
{
    private readonly IReadOnlyList<DatabaseColumn> _columns;
    private readonly List<object?[]> _rows;

    internal SqlMaterializedResultSet(IReadOnlyList<DatabaseColumn> columns, List<object?[]> rows, long affectedCount = -1)
    {
        _columns = columns;
        _rows = rows;
        AffectedCount = affectedCount;
    }

    /// <inheritdoc />
    public override DatabaseResultStatus Status => DatabaseResultStatus.Success;

    /// <inheritdoc />
    public override long AffectedCount { get; }

    /// <inheritdoc />
    public override IReadOnlyList<Diagnostic> Diagnostics => [];

    /// <inheritdoc />
    public override IReadOnlyList<DatabaseColumn> Columns => _columns;

    // Internal operators preserve CHAR comparison identity until final delivery.
    internal IReadOnlyList<object?[]> Rows => _rows;

    // A consuming window stage transfers cell ownership to augmented rows and drops
    // the input list storage immediately. This is internal to materialized operators.
    internal long RowBufferBytes => 24L + 8L * _rows.Capacity;
    internal void ClearRow(int index) => _rows[index] = [];
    internal void RemoveRows(int count) => _rows.RemoveRange(0, count);
    internal void ClearRows() { _rows.Clear(); _rows.Capacity = 0; }

    // CTAS begins consuming ownership only after its original copy admission fails.
    // Keep the result's arrays/list (and their charges) until enumeration ends; clearing
    // consumed cells does not invalidate List's enumerator or retain wide identities.
    [System.Diagnostics.DebuggerDisplay("SQL consumed result memory")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(ConsumedMemory.DebugView))]
    internal sealed class ConsumedMemory
    {
        private readonly SqlMaterializedResultSet _source;
        private SqlSelectMemory _memory;
        private int _count;

        internal ConsumedMemory(SqlMaterializedResultSet source)
        {
            _source = source;
            foreach (var row in source._rows)
            {
                _memory.Bytes += _memory.RowBytes(row, out bool wide);
                if (wide) { _memory.AddRow(row); }
            }
        }

        internal void ReleaseThrough(SqlStatementMetrics metrics, ref long reserved, long count)
        {
            while (_count < count)
            {
                var row = _source._rows[_count++];
                long bytes = _memory.RemoveConsumedPayload(row);
                Array.Clear(row);
                metrics.ReleaseHashMemory(bytes);
                reserved -= bytes;
            }
        }

        internal void Clear() => _source.ClearRows();

        private sealed class DebugView { public DebugView(ConsumedMemory value) { } }
    }

    // Admit query output retained by CTAS alongside its encoded batch and any other
    // statement reservations. The caller releases this grant after source disposal.
    internal long ReserveMemory(SqlStatementMetrics metrics, long budget, CancellationToken cancellationToken, bool plainSelect = false)
    {
        SqlSelectMemory memory = default;
        long reserved = 0;
        try
        {
            foreach (var row in _rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long bytes = memory.RowBytes(row, out bool wide);
                Reserve(bytes);
                if (wide) { memory.AddRow(row); }
            }
            return reserved;
        }
        catch
        {
            if (plainSelect) { metrics.ReleasePlainSelectMemory(reserved); }
            else { metrics.ReleaseHashMemory(reserved); }
            throw;
        }

        void Reserve(long bytes)
        {
            if (plainSelect) { metrics.ReservePlainSelectMemory(bytes, budget); }
            else { metrics.ReserveHashMemory(bytes, budget); }
            reserved += bytes;
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<DatabaseRow> GetRowsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var row in _rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new SqlMaterializedRow(row);
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override ValueTask DisposeAsync() => default;

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlMaterializedResultSet value)
        {
            _ = value;
        }
    }
}
