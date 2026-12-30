using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private async Task<DatabaseResult> ExecuteSetOperationAsync(SqlSetOperationPlan plan,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        SqlSelectMemory retainedBytes = default, seenBytes = default, countsBytes = default;
        long operandBytes = 0;
        try
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            using var recursiveScratch = RecursiveState is null ? null : new SqlWindowMemory(statement.Metrics,
                _definitions.StatementMemoryBudget, statementBudgetOnly: true);
            var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
            var comparer = new GroupKeyComparer(plan.Projections.MapToArray(projection => projection.Collation.Resolve(_subqueryValues)));
            var rows = new List<object?[]>();
            if (plan.Operator == SqlSetOperator.Union)
            {
                var seen = plan.IsAll ? null : new HashSet<object?[]>(comparer);
                foreach (var operand in plan.Operands)
                {
                    int start = rows.Count;
                    var query = operand.Query;
                    if (plan.OrderBy.Count == 0 && plan.Limit is not null)
                    {
                        var stage = SetStages.For(statement.Metrics, plan)?.Stage;
                        long remaining = UnionRows(plan) - (stage is not null && plan.IsAll ? stage.RowsWritten : start);
                        if (remaining <= 0) { break; }
                        if (plan.IsAll)
                        {
                            query = BoundRows(query, remaining);
                            if (statement.Metrics.IsAnalyzing && !ReferenceEquals(query, operand.Query))
                            { statement.Metrics.ShareAnalysis(StatementInput(operand.Query), StatementInput(query)); }
                        }
                    }
                    await MaterializeSetOperandAsync(query, operand.Values, plan, statement, cancellationToken, rows, seen).ConfigureAwait(false);
                    if (SetStages.For(statement.Metrics, plan)?.Pending is not null)
                    {
                        ReleaseSelectMemory(ref retainedBytes); ReleaseSelectMemory(ref seenBytes);
                        StartSetUnionSpill(rows, seen, plan, statement, cancellationToken);
                        rows = await ResumeSetOperandAsync(rows, plan, statement, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        try
                        {
                            for (int i = start; i < rows.Count; i++)
                            { RetainSelectRow(ref retainedBytes, rows[i]); if (seen is not null) { RetainSelectRow(ref seenBytes, rows[i], overhead: 64); } }
                        }
                        catch (SqlExecutionException failure) when (CanSpillSetOperation(statement, failure))
                        {
                            ReleaseSelectMemory(ref retainedBytes); ReleaseSelectMemory(ref seenBytes);
                            StartSetUnionSpill(rows, seen, plan, statement, cancellationToken, failure);
                        }
                    }
                    SqlRowCollector.ObserveBuffer?.Invoke("set-operand", rows);
                }
            }
            else
            {
                var left = await MaterializeSetOperandAsync(plan.Operands[0].Query, plan.Operands[0].Values, plan, statement, cancellationToken).ConfigureAwait(false);
                TryAdmitSetLeft(left, ref operandBytes, plan, statement, cancellationToken);
                var right = SetStages.For(statement.Metrics, plan)?.Pending is not null ? null : await MaterializeSetOperandAsync(plan.Operands[1].Query, plan.Operands[1].Values, plan, statement, cancellationToken).ConfigureAwait(false);
                if (SetStages.For(statement.Metrics, plan)?.Pending is not null)
                { ReleaseSelectMemory(ref operandBytes); rows = await SpillSetSidesAsync(left, right, plan, statement, cancellationToken).ConfigureAwait(false); }
                else
                {
                    try
                    {
                        operandBytes += AdmitSelectRows(right!, cancellationToken);
                        var counts = new Dictionary<object?[], int>(comparer);
                        foreach (var row in right!)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!counts.TryGetValue(row, out int count))
                            { recursiveScratch?.Reserve(64); RetainSelectRow(ref countsBytes, row, overhead: 64); }
                            counts[row] = count + 1;
                        }
                        var seen = plan.IsAll ? null : new HashSet<object?[]>(comparer);
                        // PostgreSQL src/backend/executor/nodeSetOp.c:128-160: INTERSECT ALL
                        // emits min(m,n); EXCEPT ALL emits max(m-n,0). NULL keys compare equal.
                        foreach (var row in left)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            counts.TryGetValue(row, out int count);
                            if (plan.IsAll && count > 0) { counts[row] = count - 1; }
                            bool include = plan.Operator == SqlSetOperator.Intersect ? count > 0 : count == 0;
                            if (include && (seen is null || !seen.Contains(row)))
                            {
                                if (seen is not null) { RetainSelectRow(ref seenBytes, row, overhead: 64); seen.Add(row); }
                                recursiveScratch?.Reserve(64); RetainSelectRow(ref retainedBytes, row); rows.Add(row);
                            }
                        }
                    }
                    catch (SqlExecutionException failure) when (CanSpillSetOperation(statement, failure))
                    {
                        ReleaseSelectMemory(ref operandBytes); ReleaseSelectMemory(ref retainedBytes);
                        ReleaseSelectMemory(ref seenBytes); ReleaseSelectMemory(ref countsBytes);
                        rows.Clear(); rows.Capacity = 0;
                        rows = await SpillSetSidesAsync(left, right, plan, statement, cancellationToken, failure).ConfigureAwait(false);
                    }
                }
            }
            return MaterializeSetResult(ReadSetRows(rows, SetStages.For(statement.Metrics, plan)?.Stage, cancellationToken), plan, statement, evaluator, cancellationToken);
        }
        catch (Exception failure) when (statement.Session is not null
            && SqlHashSpillMetrics.For(statement.Metrics)?.JoinStatement is not null && SqlOperatorSpillRefusal.IsTemporary(statement.Metrics, failure))
        { throw SqlOperatorSpillRefusal.Preserve(statement.Metrics, failure, _definitions.StatementMemoryBudget); }
        catch (Exception failure) { RecordSetStageFailure(statement.Metrics, plan, failure); throw; }
        finally { ReleaseSelectMemory(ref retainedBytes); ReleaseSelectMemory(ref seenBytes); ReleaseSelectMemory(ref countsBytes); ReleaseSelectMemory(ref operandBytes); ReleaseSetStages(statement.Metrics, plan); }
    }

    private Task<List<object?[]>> MaterializeSetOperandAsync(SqlPlan operand,
        IReadOnlyList<SqlBoundExpression> conversions, SqlSetOperationPlan plan,
        SqlStatementContext statement, CancellationToken cancellationToken,
        List<object?[]>? destination = null, HashSet<object?[]>? seen = null)
    {
        // Root dispatch has evaluated CanSpillSetOperation once and carried its
        // answer in the existing session slot. Every operand keeps that decision.
        return statement.Session is not null
            ? MaterializePermittedSetOperandAsync(operand, conversions, plan, statement, cancellationToken, destination, seen)
            : MaterializeSetOperandBaseAsync(operand, conversions, plan, statement, cancellationToken, destination, seen);
    }

    private async Task<List<object?[]>> MaterializeSetOperandBaseAsync(SqlPlan operand,
        IReadOnlyList<SqlBoundExpression> conversions, SqlSetOperationPlan plan,
        SqlStatementContext statement, CancellationToken cancellationToken,
        List<object?[]>? destination = null, HashSet<object?[]>? seen = null)
    {
        long resultBytes = 0;
        SqlSelectMemory retainedBytes = default, seenBytes = default;
        try
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            var parent = _subqueryValues;
            _subqueryValues = parent is null ? null : new SqlSubqueryValues(parent);
            try
            {
                await using var result = (DatabaseResultSet)await ExecuteAsync(operand, statement, cancellationToken).ConfigureAwait(false);
                resultBytes = AdmitSelectResult(result, cancellationToken);
                var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
                var rows = destination ?? new List<object?[]>();
                await foreach (var row in result.GetRowsAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var values = new object?[row.FieldCount];
                    for (int i = 0; i < values.Length; i++)
                    {
                        values[i] = SqlBinaryValue.CopyShared(SqlMaterializedRow.ReadValue(row, i, result.Columns[i].Type));
                    }
                    var converted = new object?[values.Length];
                    for (int i = 0; i < values.Length; i++)
                    {
                        converted[i] = SqlTemporalArithmetic.Promote(evaluator.Evaluate(conversions[i], values), plan.Projections[i].Type);
                    }
                    if (seen is null || !seen.Contains(converted))
                    {
                        if (RecursiveScratch is { } memory)
                        { memory.Retain(converted); memory.Reserve(32); }
                        if (seen is not null) { RetainSelectRow(ref seenBytes, converted, overhead: 64); seen.Add(converted); }
                        RetainSelectRow(ref retainedBytes, converted);
                        rows.Add(converted);
                    }
                }
                return rows;
            }
            finally { _subqueryValues = parent; }
        }
        finally { ReleaseSelectMemory(ref retainedBytes); ReleaseSelectMemory(ref seenBytes); ReleaseSelectMemory(ref resultBytes); }
    }
}
