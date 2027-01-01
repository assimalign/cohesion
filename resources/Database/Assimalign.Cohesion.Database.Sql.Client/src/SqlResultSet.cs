using System;
using System.Collections;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client.Internal;

namespace Assimalign.Cohesion.Database.Sql.Client;

/// <summary>
/// The materialized result of a row-returning SQL command: its typed columns and rows.
/// </summary>
/// <remarks>
/// This SQL client materializes the complete wire exchange. Column names resolve
/// to ordinals once and every
/// row shares that lookup, so name-based access across a large set stays cheap.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlResultSet, Count = {Count}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Client.SqlResultSet.DebugView))]
public sealed class SqlResultSet : IReadOnlyList<SqlRow>
{
    private readonly IReadOnlyList<SqlRow> _rows;

    private SqlResultSet(IReadOnlyList<SqlColumn> columns, IReadOnlyList<SqlRow> rows, IReadOnlyList<ProtocolDiagnostic> diagnostics, long affectedCount)
    {
        Columns = columns;
        _rows = rows;
        Diagnostics = diagnostics;
        AffectedCount = affectedCount;
    }

    /// <summary>Gets the statement warnings and errors.</summary>
    public IReadOnlyList<ProtocolDiagnostic> Diagnostics { get; }

    /// <summary>
    /// Gets the result columns in ordinal order.
    /// </summary>
    public IReadOnlyList<SqlColumn> Columns { get; }

    /// <summary>
    /// Gets the number of rows in the result set.
    /// </summary>
    public int Count => _rows.Count;

    /// <summary>Gets the number of rows affected by a write, including a write with RETURNING; -1 for SELECT.</summary>
    public long AffectedCount { get; }

    /// <summary>
    /// Gets the row at the given index.
    /// </summary>
    /// <param name="index">The zero-based row index.</param>
    /// <returns>The row.</returns>
    public SqlRow this[int index] => _rows[index];

    /// <inheritdoc />
    public IEnumerator<SqlRow> GetEnumerator() => _rows.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    /// Projects the SQL protocol's materialized result into a typed result set.
    /// </summary>
    /// <param name="result">The materialized SQL protocol result.</param>
    /// <returns>The typed result set.</returns>
    internal static SqlResultSet FromProtocolResult(SqlProtocolResult result)
    {
        var columns = new SqlColumn[result.Columns.Count];
        var ordinals = new Dictionary<string, int>(result.Columns.Count, StringComparer.Ordinal);

        for (int index = 0; index < result.Columns.Count; index++)
        {
            SqlProtocolColumn column = result.Columns[index];
            columns[index] = new SqlColumn(column.Name, index, column.Type, column.MaxLength, column.ElementType);

            // First column wins on a duplicate name so name-based access is stable;
            // callers with duplicated projection names use ordinal access.
            ordinals.TryAdd(column.Name, index);
        }

        var rows = new SqlRow[result.Rows.Count];

        for (int index = 0; index < result.Rows.Count; index++)
        {
            rows[index] = new SqlRow(result.Rows[index], ordinals);
        }

        return new SqlResultSet(columns, rows, result.Diagnostics, result.AffectedCount);
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Client.SqlResultSet _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Client.SqlResultSet value)
        {
            _target = value;
        }

        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Protocol.ProtocolDiagnostic> Diagnostics => _target.Diagnostics;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Client.SqlColumn> Columns => _target.Columns;
        public int Count => _target.Count;
        public long AffectedCount => _target.AffectedCount;
    }
}
