using System;
using System.Collections.Generic;
using System.Diagnostics;


namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The rows a statement keeps by key for the tables that its subqueries read once per outer row.
/// </summary>
/// <remarks>
/// Kept rows are never needed: a scan gives the same rows. So they do not fail a statement and take no
/// memory from it. A reservation that finds no room beside them drops them, and their bytes are not part
/// of <see cref="SqlStatementMetrics.HashMemoryBytes"/>, from which other operators work out what they
/// may hold. All of them together take half of the budget at most.
/// </remarks>
[DebuggerDisplay("SqlKeptRows")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlKeptRows : IDisposable
{
    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private readonly Dictionary<SqlKeyedRowsPath, SqlKeptScan> _scans = new(ReferenceEqualityComparer.Instance);
    private Dictionary<SqlJoinStep, SqlKeptJoin>? _joins;
    private Dictionary<SqlJoinStep, SqlJoinStep>? _loops;
    private long _bytes;
    private bool _isClosed;

    internal SqlKeptRows(SqlStatementMetrics metrics, long budget)
    {
        _metrics = metrics;
        _budget = budget;
    }

    /// <summary>
    /// Gets the bytes that all kept rows take.
    /// </summary>
    internal long Bytes => _bytes;

    /// <summary>
    /// Gets the most bytes that all kept rows may take.
    /// </summary>
    internal long Limit => _budget / 2;

    /// <summary>
    /// Begins a run of a path.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="source">The table it reads.</param>
    /// <param name="target">Keep the location and writer with its values.</param>
    /// <returns>The kept rows of the path, or null when the run reads the table itself.</returns>
    internal SqlKeptScan? Begin(SqlKeyedRowsPath path, SqlRelationSource source, bool target = false)
    {
        if (_isClosed) { return null; }
        if (!_scans.TryGetValue(path, out var scan))
        {
            scan = new SqlKeptScan(this, path, source, target);
            _scans.Add(path, scan);
        }
        return scan.Begin() ? scan : null;
    }

    /// <summary>
    /// Finds what a path kept.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The kept rows, or null when the path never ran.</returns>
    internal SqlKeptScan? Find(SqlKeyedRowsPath path) => _scans.GetValueOrDefault(path);

    /// <summary>
    /// Finds what a join step keeps.
    /// </summary>
    /// <param name="step">The step.</param>
    /// <returns>The paths of the step, or null before <see cref="AddJoin"/>.</returns>
    internal SqlKeptJoin? FindJoin(SqlJoinStep step) => _joins?.GetValueOrDefault(step);

    /// <summary>
    /// Remembers what a join step keeps, because the rows are found by the identity of their path.
    /// </summary>
    /// <param name="step">The step.</param>
    /// <param name="join">The paths of the step.</param>
    /// <returns>The paths.</returns>
    internal SqlKeptJoin AddJoin(SqlJoinStep step, SqlKeptJoin join)
    {
        (_joins ??= new(ReferenceEqualityComparer.Instance)).Add(step, join);
        return join;
    }

    /// <summary>
    /// Gets the nested loop that takes the place of a step with a hash. It is the same one in every run, because
    /// what a step keeps is found by the step itself.
    /// </summary>
    /// <param name="step">The step.</param>
    /// <returns>The nested loop.</returns>
    internal SqlJoinStep GetLoop(SqlJoinStep step)
    {
        _loops ??= new(ReferenceEqualityComparer.Instance);
        if (!_loops.TryGetValue(step, out var loop))
        {
            loop = step with { Hash = null };
            _loops.Add(step, loop);
        }
        return loop;
    }

    /// <summary>
    /// Makes room for the memory another operator needs.
    /// </summary>
    /// <param name="bytes">The bytes the operator is about to reserve.</param>
    /// <param name="budget">The budget it reserves them from.</param>
    internal void Yield(long bytes, long budget)
    {
        if (_bytes == 0 || bytes <= budget - _metrics.HashMemoryBytes - _bytes) { return; }
        foreach (var scan in _scans.Values)
        {
            if (scan.Rows is not null) { scan.Refuse(); }
        }
    }

    /// <summary>
    /// Drops the rows when the statement writes, because a later run can read what it wrote.
    /// </summary>
    internal void Forget()
    {
        foreach (var scan in _scans.Values) { scan.Restart(); }
    }

    internal bool TryReserve(long bytes)
    {
        if (bytes > Limit - _bytes || bytes > _budget - _metrics.HashMemoryBytes - _bytes) { return false; }
        _bytes += bytes;
        return true;
    }

    internal void Release(long bytes) => _bytes -= bytes;

    /// <summary>
    /// Ends the open scans and drops the rows. A later run reads its table itself.
    /// </summary>
    public void Dispose()
    {
        _isClosed = true;
        foreach (var scan in _scans.Values) { scan.Dispose(); }
    }

    internal SqlKeyedRows NewRows() => new(_metrics, _budget, Limit, kept: this);

    private sealed class DebugView
    {
        public DebugView(SqlKeptRows value)
        {
            _ = value;
        }
    }
}
