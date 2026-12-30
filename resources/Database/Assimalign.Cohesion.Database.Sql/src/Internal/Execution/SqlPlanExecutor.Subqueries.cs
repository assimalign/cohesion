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
        SqlDeferredAccess? access, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var parent = _subqueryValues;
        bool deferred = false;
        for (int index = 0; index < queries.Count; index++) { deferred |= queries[index].IsDeferred; }
        var frame = CreateSubqueryFrame(queries, deferred);
        frame.PrepareDmlValues = deferred && input is (SqlInsertPlan or SqlUpdatePlan);
        _subqueryValues = frame;
        try
        {
            input = await PrepareSubqueryInputAsync(input, frame, queries, access, statement, false, cancellationToken).ConfigureAwait(false);
            return await ExecuteAsync(input, statement, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            access?.Release(statement.Metrics);
            frame.ClearCorrelated(RecursiveState?.Memory);
            frame.ReleaseMemory(RecursiveState?.Memory);
            _subqueryValues = parent;
        }
    }

    private async ValueTask<SqlPlan> PrepareSubqueryInputAsync(SqlPlan input, SqlSubqueryValues frame,
        IReadOnlyList<SqlSubqueryBinding> queries, SqlDeferredAccess? access, SqlStatementContext statement,
        bool spillRoot, CancellationToken cancellationToken)
    {
        // Only the count expressions need a value before we know whether a row is needed.
        if (frame.HasRowCounts) { await PrepareSubqueryCountsAsync(input, statement, cancellationToken).ConfigureAwait(false); }
        var (limit, _) = RowCounts(input);
        if (limit is { Expression: not null, KnownCount: null } || frame.HasRowCounts)
        {
            input = InitializeWindow(input, cancellationToken);
            if (RowCounts(input).Limit?.Count == 0) { return input; }
        }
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
        return ChooseDeferred(input, access, frame, statement, cancellationToken);
    }

    private SqlSubqueryValues CreateSubqueryFrame(IReadOnlyList<SqlSubqueryBinding> queries, bool deferred)
        => ChargesSelectBuffers && !SkipsDmlReservation("frame")
            ? SqlSubqueryValues.WithMemory(_subqueryValues, queries[0].ScopeId, queries, deferred, _metrics!, _definitions.StatementMemoryBudget)
            : new SqlSubqueryValues(_subqueryValues, queries[0].ScopeId, queries, lazy: deferred);

    private Task<object?[]> MaterializeSubqueryAsync(SqlSubqueryBinding query, SqlStatementContext statement, CancellationToken cancellationToken)
        => RecursiveState is not null ? MaterializeRecursiveSubqueryAsync(query, statement, cancellationToken)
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
                    bool found = false;
                    if (query.Kind == SqlSubqueryKind.Array)
                    {
                        var array = await CollectArrayAsync(query, result, cancellationToken).ConfigureAwait(false);
                        AppendMembership(result, rows, array, ref retainedBytes, query, statement, cancellationToken, parent?.Window);
                    }
                    else
                    {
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
                            AppendMembership(result, rows, value, ref retainedBytes, query, statement, cancellationToken, parent?.Window);
                        }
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
                    // EXISTS and an empty scalar need no value from the child.
                    // Build their one-element vector after releasing its rows.
                    if (query.Kind == SqlSubqueryKind.Exists || query.Kind == SqlSubqueryKind.Scalar && !found)
                    {
                        object? value = query.Kind == SqlSubqueryKind.Exists ? query.IsNegated != found : null;
                        ReserveSelectMemory(ref vectorBytes, 32);
                        RetainSelectValue(ref vectorBytes, value);
                        return [value];
                    }
                    if (rows is not [SqlMembershipVector] &&
                        AdmitMembershipCopy(rows, null, 24L + 8L * rows.Count, ref retainedBytes, ref vectorBytes, query, statement, cancellationToken, parent?.Window))
                    {
                        foreach (var value in rows)
                        {
                            if (!AdmitMembershipCopy(rows, value, 0, ref retainedBytes, ref vectorBytes, query, statement, cancellationToken, parent?.Window)) { break; }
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
}
