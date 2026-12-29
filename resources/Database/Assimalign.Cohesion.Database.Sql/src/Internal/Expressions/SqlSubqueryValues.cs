using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The values one query execution frame materialized, by slot (<see cref="SqlSubquerySlot.Id"/>):
/// what a bound scalar subquery, <c>EXISTS</c> or <c>IN (subquery)</c> reads. The executor fills a
/// slot before it runs the plan that reads it and clears it afterwards, so evaluation never opens a
/// query, session or read view (PostgreSQL keeps an init plan's output the same way, as a
/// <c>PARAM_EXEC</c> parameter the plan reads by number).
/// </summary>
/// <remarks>
/// Each nested query execution owns a frame linked to its enclosing frame. Correlated values and
/// prepared lazy-branch conditions expire when the frame advances to another row; independent
/// child values and derived rows are cached under the enclosing statement snapshot. Outer references
/// read the row retained by the named enclosing frame. Execution has one logical thread, so these
/// frame-local stores need no synchronization.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlSubqueryValues")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlSubqueryValues.DebugView))]
internal class SqlSubqueryValues
{
    private object?[]?[] _values = new object?[]?[4];
    private readonly SqlSubqueryValues? _parent;
    private readonly int _scope;

    internal SqlSubqueryValues(SqlSubqueryValues? parent = null, int scope = -1,
        IReadOnlyList<SqlSubqueryBinding>? queries = null, bool lazy = false, bool ownStatementValues = false)
    {
        _parent = parent;
        _scope = scope;
        Queries = queries is null ? [] : new Dictionary<int, SqlSubqueryBinding>(queries.Count);
        StatementValues = ownStatementValues || parent is null ? new SqlStatementValues() : parent.StatementValues;
        HasCorrelatedQueries = lazy;
        for (int i = 0; queries is not null && i < queries.Count; i++)
        {
            Queries.Add(queries[i].Slot, queries[i]);
            HasCorrelatedQueries |= queries[i].IsCorrelated;
            HasRowCounts |= queries[i].IsRowCount;
        }
        Evaluated = HasCorrelatedQueries || HasRowCounts ? new() : null;
    }

    internal Dictionary<int, SqlSubqueryBinding> Queries { get; }
    internal SqlSubqueryValues? Parent => _parent;
    // Deferred access paths use the identity of these values as their cache key.
    internal SqlStatementValues StatementValues { get; }
    internal bool HasCorrelatedQueries { get; }
    internal bool HasRowCounts { get; }

    // True when each query of this frame has its values in memory. A plan then reads them like
    // constants, whatever stage it is in. A list in a file has a reader with memory of its own.
    internal bool HoldsEveryValue
    {
        get
        {
            if (HasCorrelatedQueries) { return false; }
            foreach (int slot in Queries.Keys)
            { if (!TryGet(slot, out var values) || SqlMembershipVector.For(values) is not null) { return false; } }
            return true;
        }
    }

    internal bool PrepareDmlValues { get; set; }
    internal bool PreparingOperandsInOrder { get; set; }
    internal object?[]? Row { get; private set; }
    internal Dictionary<SqlBoundExpression, object?>? Evaluated { get; }

    // Only a frame registering queries needs a reservation. Ordinary per-invocation
    // evaluation frames keep their original layout and allocation.
    internal static SqlSubqueryValues WithMemory(SqlSubqueryValues? parent, int scope,
        IReadOnlyList<SqlSubqueryBinding> queries, bool lazy, SqlStatementMetrics metrics, long budget, bool ownStatementValues = false)
        => new BudgetedValues(parent, scope, queries, lazy, metrics, budget, ownStatementValues);

    internal SqlStatementMetrics? MemoryMetrics
    {
        get
        {
            for (var frame = this; frame is not null; frame = frame._parent)
            { if (frame is BudgetedValues budgeted) { return budgeted.Metrics; } }
            return null;
        }
    }

    internal void Admit(object?[] values, bool correlated, bool perExecution = false)
    {
        if (this is not BudgetedValues budgeted) { return; }
        long bytes = SqlSelectMemory.VectorBytes(values);
        if (!correlated && !perExecution) { AdmitIndependent(bytes); return; }
        budgeted.Metrics.ReservePlainSelectMemory(bytes, budgeted.Budget);
        if (correlated) { budgeted.CorrelatedBytes += bytes; }
        else { budgeted.StatementBytes += bytes; }
    }

    internal void AdmitIndependent(long bytes)
    {
        if (IndependentOwner() is not { } owner) { return; }
        owner.Metrics.ReservePlainSelectMemory(bytes, owner.Budget);
        owner.StatementBytes += bytes;
    }

    internal void ReleaseIndependent(long bytes)
    {
        if (IndependentOwner() is not { } owner) { return; }
        owner.Metrics.ReleasePlainSelectMemory(bytes);
        owner.StatementBytes -= bytes;
    }

    private BudgetedValues? IndependentOwner()
    {
        if (this is not BudgetedValues owner) { return null; }
        for (var frame = _parent; frame is not null && ReferenceEquals(frame.StatementValues, StatementValues); frame = frame._parent)
        { if (frame is BudgetedValues parent) { owner = parent; } }
        return owner;
    }

    // Keys that come from the values of independent subqueries live as long as those values.
    // False when no frame that shares them has memory of its own.
    internal bool TryAdmitIndependent(long bytes)
    {
        for (var frame = this; frame is not null && ReferenceEquals(frame.StatementValues, StatementValues); frame = frame._parent)
        {
            if (frame is not BudgetedValues) { continue; }
            frame.AdmitIndependent(bytes);
            return true;
        }
        return false;
    }

    internal bool OwnsStatementValues => _parent is null || !ReferenceEquals(_parent.StatementValues, StatementValues);

    internal SqlWindowMemory.Stage? Window => (this as BudgetedValues)?.ExpressionOwner;

    internal long StatementMemoryBytes
    {
        get
        {
            BudgetedValues? owner = null;
            for (var frame = this; frame is not null; frame = frame._parent)
            { if (frame is BudgetedValues budgeted) { owner = budgeted; } }
            return owner?.StatementBytes ?? 0;
        }
    }

    // Detach the final input row before sorting. A partition may retain values
    // consumed by its aggregate until EndPartition, even across row changes.
    internal WindowScope BeginWindow(SqlWindowMemory.Stage memory)
    {
        if (this is not BudgetedValues budgeted || !HasCorrelatedQueries) { return default; }
        EndRow();
        budgeted.ExpressionOwner = memory;
        return new WindowScope(this);
    }

    internal void EndRow()
    {
        Row = null;
        Evaluated?.Clear();
        ClearCorrelated(Window);
    }

    internal readonly struct WindowScope : IDisposable
    {
        private readonly SqlSubqueryValues? _frame;
        internal WindowScope(SqlSubqueryValues frame) { _frame = frame; }
        public void Dispose()
        {
            if (_frame is not BudgetedValues frame) { return; }
            frame.EndRow();
            frame.ExpressionOwner = null;
        }
    }

    internal void ReleaseMemory(SqlWindowMemory? countMemory = null)
    {
        if (countMemory is not null)
        {
            foreach (var query in Queries.Values)
            {
                if (query.IsRowCount && TryGet(query.Slot, out var values)) { countMemory.ReleaseRow(values); }
            }
        }
        if (OwnsStatementValues)
        {
            foreach (var pair in StatementValues)
            {
                StatementValues.ReleaseMembership(pair.Value);
                SqlMembershipVector.For(pair.Value)?.Dispose();
            }
        }
        if (this is not BudgetedValues budgeted) { return; }
        budgeted.Metrics.ReleasePlainSelectMemory(budgeted.StatementBytes + budgeted.CorrelatedBytes);
        budgeted.StatementBytes = 0; budgeted.CorrelatedBytes = 0; budgeted.ExpressionOwner = null;
    }

    private sealed class BudgetedValues : SqlSubqueryValues
    {
        internal readonly SqlStatementMetrics Metrics;
        internal readonly long Budget;
        internal long StatementBytes;
        internal SqlWindowMemory.Stage? ExpressionOwner;
        internal long CorrelatedBytes;

        internal BudgetedValues(SqlSubqueryValues? parent, int scope, IReadOnlyList<SqlSubqueryBinding> queries,
            bool lazy, SqlStatementMetrics metrics, long budget, bool ownStatementValues) : base(parent, scope, queries, lazy, ownStatementValues)
        { Metrics = metrics; Budget = budget; }
    }

    internal void BeginRow(object?[] row, SqlWindowMemory? memory = null)
    {
        if (ReferenceEquals(Row, row)) { return; }
        Row = row;
        Evaluated?.Clear();
        ClearCorrelated(memory ?? Window);
    }

    internal void ClearCorrelated(SqlWindowMemory? memory)
    {
        if (this is BudgetedValues budgeted)
        { budgeted.Metrics.ReleasePlainSelectMemory(budgeted.CorrelatedBytes); budgeted.CorrelatedBytes = 0; }
        foreach (var query in Queries.Values)
        {
            if (!query.IsCorrelated) { continue; }
            if (TryGet(query.Slot, out var values))
            {
                if (SqlMembershipVector.For(values) is { } vector) { vector.Dispose(); }
                else { memory?.ReleaseSubquery(values); }
            }
            Clear(query.Slot);
        }
    }

    internal SqlSubqueryValues FindScope(int scope)
    {
        for (var frame = this; frame is not null; frame = frame._parent)
        {
            if (frame._scope == scope) { return frame; }
        }
        throw DatabaseException.CreateEngineFailure(SqlExecutionException.InternalErrorCode, ErrorMessages.SubqueryFrameMissing);
    }

    /// <summary>Records the values a subquery materialized.</summary>
    /// <param name="slot">The subquery's slot.</param>
    /// <param name="values">A scalar subquery's one value (NULL when it returned no row), an <c>EXISTS</c>'s Boolean, or every value of an <c>IN</c> subquery.</param>
    internal void Set(int slot, object?[] values)
    {
        if (slot >= _values.Length)
        {
            Array.Resize(ref _values, Math.Max(slot + 1, _values.Length * 2));
        }

        _values[slot] = values;
    }

    /// <summary>Forgets a slot's values once the plan that read them has run.</summary>
    /// <param name="slot">The subquery's slot.</param>
    internal void Clear(int slot)
    {
        if (slot < _values.Length)
        {
            _values[slot] = null;
        }
    }

    /// <summary>Gets a slot's values when its subquery has been materialized.</summary>
    /// <param name="slot">The subquery's slot.</param>
    /// <param name="values">The values.</param>
    /// <returns><see langword="true"/> when the slot holds values.</returns>
    internal bool TryGet(int slot, [NotNullWhen(true)] out object?[]? values)
    {
        values = slot < _values.Length ? _values[slot] : null;
        return values is not null;
    }

    /// <summary>
    /// Gets a slot's values. A slot read before its plan materialized it is an executor defect, not a
    /// user error.
    /// </summary>
    /// <param name="subqueries">The store, or null when the statement materialized no subquery.</param>
    /// <param name="slot">The subquery's slot.</param>
    /// <returns>The values.</returns>
    /// <exception cref="DatabaseException">The slot has not been materialized.</exception>
    internal static object?[] Get(SqlSubqueryValues? subqueries, int slot)
        => subqueries is not null && subqueries.TryGet(slot, out var values)
            ? values
            : throw DatabaseException.CreateEngineFailure(SqlExecutionException.InternalErrorCode, ErrorMessages.EvaluatorNotMaterializedSqlPlanning);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlSubqueryValues value)
        {
            _ = value;
        }
    }
}
