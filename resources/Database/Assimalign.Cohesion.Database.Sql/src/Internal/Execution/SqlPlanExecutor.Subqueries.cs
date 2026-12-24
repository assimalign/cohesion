using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    /// <summary>Runs independent children once and registers correlated children in this execution's frame.</summary>
    private async Task<DatabaseResult> ExecuteSubqueriesAsync(SqlPlan input, IReadOnlyList<SqlSubqueryBinding> queries,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var parent = _subqueryValues;
        bool deferred = false;
        for (int index = 0; index < queries.Count; index++) { deferred |= queries[index].IsDeferred; }
        var frame = CreateSubqueryFrame(queries, deferred);
        frame.PrepareDmlValues = deferred && input is (SqlInsertPlan or SqlUpdatePlan);
        _subqueryValues = frame;
        try
        {
            await FillSubqueryFrameAsync(frame, queries, statement, false, cancellationToken).ConfigureAwait(false);
            return await (frame.HasRowCounts ? ExecuteCountedAsync(input, statement, cancellationToken)
                : ExecuteAsync(input, statement, cancellationToken)).ConfigureAwait(false);
        }
        finally { frame.ClearCorrelated(RecursiveState?.Memory); frame.ReleaseMemory(RecursiveState?.Memory ?? SqlWindowMemory.For(statement.Metrics)); _subqueryValues = parent; }
    }

    private async ValueTask FillSubqueryFrameAsync(SqlSubqueryValues frame, IReadOnlyList<SqlSubqueryBinding> queries,
        SqlStatementContext statement, bool spillRoot, CancellationToken cancellationToken)
    {
        foreach (var query in queries)
        {
            if (query.IsCorrelated || query.IsDeferred || query.IsRowCount) { continue; }
            if (!frame.StatementValues.TryGetValue(query.Slot, out var values))
            {
                var child = spillRoot && query.Kind is not (SqlSubqueryKind.Scalar or SqlSubqueryKind.Exists)
                    ? statement.WithoutSession() : statement;
                values = await MaterializeSubqueryAsync(query, child, cancellationToken).ConfigureAwait(false);
                values = AdmitSubqueryValues(frame, query, values, statement, cancellationToken);
                frame.StatementValues.Add(query.Slot, values);
            }
            frame.Set(query.Slot, values);
        }
    }

    private SqlSubqueryValues CreateSubqueryFrame(IReadOnlyList<SqlSubqueryBinding> queries, bool deferred)
        => ChargesAdditionalSelectBuffers && !SkipsDmlReservation("frame")
            ? SqlSubqueryValues.WithMemory(_subqueryValues, queries[0].ScopeId, queries, deferred, _metrics!, _definitions.StatementMemoryBudget)
            : new SqlSubqueryValues(_subqueryValues, queries[0].ScopeId, queries, lazy: deferred);

    private Task<object?[]> MaterializeSubqueryAsync(SqlSubqueryBinding query, SqlStatementContext statement, CancellationToken cancellationToken)
        => RecursiveState is not null ? MaterializeRecursiveSubqueryAsync(query, statement, cancellationToken)
            : SqlWindowMemory.For(statement.Metrics) is { } memory
            ? MaterializeWindowSubqueryAsync(query, statement, cancellationToken, memory)
            : MaterializePlainSubqueryAsync(query, statement, cancellationToken);

    // The array is one value in its owning frame. Keep the child's original
    // order and do not apply the two-row scalar cardinality shortcut.
    private static async Task<SqlArray> CollectArrayAsync(SqlSubqueryBinding query, DatabaseResultSet result,
        CancellationToken token)
    {
        using var items = new SqlArrayOperations.Result(query.UseSite.TypeInfo!.ElementType!,
            SqlJsonPathExecution.ForExpression(token), 0);
        await foreach (var row in result.GetRowsAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            items.Add(SqlMaterializedRow.ReadValue(row, 0, result.Columns[0].Type));
        }
        return items.Complete();
    }

    private async Task<object?[]> MaterializePlainSubqueryAsync(SqlSubqueryBinding query, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        long resultBytes = 0;
        SqlSelectMemory retainedBytes = default, vectorBytes = default;
        statement.Metrics.BeginInternalResult();
        if (CanSpillMembership(query, statement)) { statement.Metrics.BeginStageResult(); }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parent = _subqueryValues;
            // A child without subqueries still has its own execution frame, so its row
            // evaluation cannot replace the row retained by the enclosing frame.
            _subqueryValues = new SqlSubqueryValues(parent);
            try
            {
                bool boundedBody = CanBoundSubqueryBody(query);
                _definitions.ObserveSelectRetention?.Invoke("subquery-body", boundedBody, 0);
                await using var result = (DatabaseResultSet)await (boundedBody
                    ? ExecuteBoundedSubqueryBodyAsync(query.Query, statement, cancellationToken, 2)
                    : ExecuteMembershipChildAsync(query, statement, cancellationToken)).ConfigureAwait(false);
                var rows = new List<object?>();
                try
                {
                    resultBytes += AdmitMembershipInput(result, rows, query, statement, cancellationToken);
                    if (result is SqlSpilledResultSet spilled)
                    { resultBytes += spilled.ReserveReader(statement.Metrics, _definitions.StatementMemoryBudget); }
                    if (!boundedBody && result is SqlMaterializedResultSet body)
                    { _definitions.ObserveSelectRetention?.Invoke("subquery-body", false, body.Rows.Count); }
                    if (query.Kind == SqlSubqueryKind.Array)
                    {
                        var array = await CollectArrayAsync(query, result, cancellationToken).ConfigureAwait(false);
                        AppendMembership(result, rows, array, ref retainedBytes, query, statement, cancellationToken);
                    }
                    else
                    {
                        bool found = false;
                        await foreach (var row in result.GetRowsAsync(cancellationToken).ConfigureAwait(false))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (query.Kind == SqlSubqueryKind.Scalar && found)
                            {
                                throw new SqlExecutionException(SqlExecutionException.CardinalityCode, ErrorMessages.ScalarSubqueryCardinality);
                            }
                            found = true;
                            if (query.Kind == SqlSubqueryKind.Exists) { break; }
                            var value = SqlMaterializedRow.ReadValue(row, 0, result.Columns[0].Type);
                            AppendMembership(result, rows, value, ref retainedBytes, query, statement, cancellationToken);
                        }
                        if (query.Kind == SqlSubqueryKind.Exists) { rows.Add(query.IsNegated ? !found : found); }
                        else if (query.Kind == SqlSubqueryKind.Scalar && !found) { rows.Add(null); }
                    }
                    // Completed async frames can retain a disposed child, especially when
                    // EXISTS stopped enumeration early. Only the copied values belong to
                    // the statement cache; drop the child's owned source cells and buffer
                    // before a subsequent window acquires its grant.
                    if (result is SqlMaterializedResultSet materialized)
                    {
                        for (int index = 0; index < materialized.Rows.Count; index++)
                        {
                            Array.Clear(materialized.Rows[index]);
                        }
                        materialized.ClearRows();
                        ReleaseSelectMemory(ref resultBytes);
                    }
                    if (result is SqlSpilledResultSet) { ReleaseSelectMemory(ref resultBytes); }
                    if (rows is not [SqlMembershipVector] &&
                        AdmitMembershipCopy(rows, null, 24L + 8L * rows.Count, ref retainedBytes, ref vectorBytes, query, statement, cancellationToken))
                    {
                        foreach (var value in rows)
                        {
                            if (!AdmitMembershipCopy(rows, value, 0, ref retainedBytes, ref vectorBytes, query, statement, cancellationToken)) { break; }
                        }
                    }
                    return FinishMembership(rows);
                }
                finally { DiscardMembership(rows); }
            }
            finally { _subqueryValues = parent; }
        }
        finally
        {
            if (CanSpillMembership(query, statement)) { statement.Metrics.EndStageResult(); }
            statement.Metrics.EndInternalResult();
            ReleaseSelectMemory(ref retainedBytes); ReleaseSelectMemory(ref vectorBytes); ReleaseSelectMemory(ref resultBytes);
        }
    }

    // This separate state machine charges child result buffers only inside a window.
    private async Task<object?[]> MaterializeWindowSubqueryAsync(SqlSubqueryBinding query, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlWindowMemory memory)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parent = _subqueryValues;
        // A child without subqueries still has its own execution frame, so its row
        // evaluation cannot replace the row retained by the enclosing frame.
        _subqueryValues = new SqlSubqueryValues(parent);
        try
        {
            await using var result = (DatabaseResultSet)await ExecuteMembershipChildAsync(query, statement, cancellationToken).ConfigureAwait(false);
            var rows = new List<object?>();
            long bufferBytes = 0;
            try
            {
                // The child crossed its original result admission before the window
                // could adopt it. Keep the vector indexed on this transfer too.
                if (SqlMembershipVector.InputRefusal(result) is { } childRefusal)
                { DrainMembership(rows, query, statement, childRefusal, cancellationToken); }
                // An inner window transfers its result after releasing its stage grant.
                else if (result is SqlMaterializedResultSet materialized)
                {
                    int adopted = 0;
                    try
                    {
                        foreach (var source in materialized.Rows) { memory.Retain(source); adopted++; }
                    }
                    catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure) && CanSpillMembership(query, statement))
                    {
                        ValidateMembershipInput(result, failure, cancellationToken);
                        for (int i = 0; i < adopted; i++) { memory.ReleaseRow(materialized.Rows[i]); }
                        DrainMembership(rows, query, statement, failure, cancellationToken);
                    }
                }
                if (query.Kind == SqlSubqueryKind.Array)
                {
                    object?[] array = [await CollectArrayAsync(query, result, cancellationToken).ConfigureAwait(false)];
                    memory.RetainResult(array, transient: query.IsCorrelated);
                    return array;
                }
                bool found = false;
                await foreach (var row in result.GetRowsAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (query.Kind == SqlSubqueryKind.Scalar && found)
                    {
                        throw new SqlExecutionException(SqlExecutionException.CardinalityCode, ErrorMessages.ScalarSubqueryCardinality);
                    }
                    found = true;
                    if (query.Kind == SqlSubqueryKind.Exists) { break; }
                    Add(SqlMaterializedRow.ReadValue(row, 0, result.Columns[0].Type));
                }
                if (query.Kind == SqlSubqueryKind.Exists) { Add(query.IsNegated ? !found : found); }
                else if (query.Kind == SqlSubqueryKind.Scalar && !found) { Add(null); }
                if (rows is not [SqlMembershipVector])
                {
                    var values = rows.ToArray();
                    try { memory.RetainResult(values, transient: query.IsCorrelated); return values; }
                    catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure) && CanSpillMembership(query, statement))
                    { StartVector(failure); }
                }
                var handle = ((SqlMembershipVector)rows[0]!).Finish();
                rows.Clear();
                return handle;

                void Add(object? value)
                {
                    if (rows is [SqlMembershipVector vector]) { vector.Append(value); vector.ClearConsumed(result, memory); return; }
                    try
                    {
                        if (rows.Count == rows.Capacity)
                        {
                            int capacity = rows.Capacity == 0 ? 4 : checked(rows.Capacity * 2);
                            long next = 24L + 8L * capacity;
                            memory.Reserve(next);
                            rows.Capacity = capacity;
                            memory.Release(bufferBytes);
                            bufferBytes = next;
                        }
                        if (value is not null) { memory.RetainValue(value); }
                        rows.Add(value);
                    }
                    catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure) && CanSpillMembership(query, statement))
                    {
                        SqlMembershipVector.Validate(value, _definitions.StatementMemoryBudget, failure, cancellationToken);
                        var spill = StartVector(failure);
                        spill.Append(value);
                        spill.ClearConsumed(result, memory);
                    }
                }

                SqlMembershipVector StartVector(SqlExecutionException failure)
                {
                    foreach (var value in rows) { if (value is not null) { memory.ReleaseValue(value); } }
                    memory.Release(bufferBytes);
                    bufferBytes = 0;
                    try
                    {
                        ValidateMembershipInput(result, failure, cancellationToken);
                        var vector = DrainMembership(rows, query, statement, failure, cancellationToken);
                        vector.OwnsWindowInput = true;
                        vector.ClearConsumed(result, memory);
                        return vector;
                    }
                    catch { DiscardMembership(rows); rows.Clear(); throw; }
                }
            }
            finally
            {
                if (rows is [SqlMembershipVector vector]) { vector.Dispose(); }
                else { foreach (var value in rows) { if (value is not null) { memory.ReleaseValue(value); } } }
                memory.Release(bufferBytes);
            }
        }
        finally { _subqueryValues = parent; }
    }
}
