using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private bool CanSpillSetOperation(SqlSetOperationPlan plan)
        => CanPipelineSelectRetention(setsAside: true) // The root that asks sets the share aside next.
            && CanSpillValues
            && plan.Projections.TrueForAll(projection => projection.Collation.IsFixed) && !HasOperatorSpillCorrelation(plan);

    // Set output had no spill permission at the base. Keep its original memory
    // refusal if this newly permitted final sort/output handoff cannot use temp;
    // an older operand's own temporary failure never enters this wrapper.
    private DatabaseResult MaterializeSetResult(IEnumerable<object?[]> rows, SqlSetOperationPlan plan,
        SqlStatementContext statement, SqlExpressionEvaluator evaluator, CancellationToken token)
    {
        bool previous = statement.Metrics.IsSetOutput;
        statement.Metrics.IsSetOutput = statement.Session is not null;
        try
        {
            return MaterializeSelect(rows, plan.Projections, plan.OrderBy, plan.Limit, plan.Offset,
                false, evaluator, null, token, spillOwner: statement.Session);
        }
        catch (Exception failure) when (statement.Session is not null && SqlOperatorSpillRefusal.IsTemporary(statement.Metrics, failure))
        { throw SqlOperatorSpillRefusal.Preserve(statement.Metrics, failure, _definitions.StatementMemoryBudget); }
        finally { statement.Metrics.IsSetOutput = previous; }
    }

    private static bool HasOperatorSpillCorrelation(SqlDerivedRelation relation)
    {
        if (relation.IsCorrelated) { return true; }
        if (relation.HasNoSpillCorrelation) { return false; }
        if (HasOperatorSpillCorrelation(relation.Query)) { return true; }
        relation.HasNoSpillCorrelation = true;
        return false;
    }

    internal static bool HasOperatorSpillCorrelation(SqlPlan plan)
    {
        try
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (plan)
            {
                case SqlCorrelatedSubqueryPlan: return true;
                case SqlSubqueryPlan subquery:
                    foreach (var query in subquery.Queries)
                    { if (query.IsCorrelated || query.IsDeferred || HasOperatorSpillCorrelation(query.Query)) { return true; } }
                    return HasOperatorSpillCorrelation(subquery.Input);
                case SqlJoinPlan join:
                    foreach (var binding in join.Bindings)
                    { if (binding.Source.Derived is { } derived && HasOperatorSpillCorrelation(derived)) { return true; } }
                    return false;
                case SqlWithPlan with:
                    foreach (var relation in with.Relations)
                    { if (HasOperatorSpillCorrelation(relation)) { return true; } }
                    return HasOperatorSpillCorrelation(with.Input);
                case SqlSetOperationPlan set:
                    foreach (var operand in set.Operands)
                    { if (HasOperatorSpillCorrelation(operand.Query)) { return true; } }
                    return false;
                case SqlDistinctOnPlan distinctOn: return HasOperatorSpillCorrelation(distinctOn.Input);
                case SqlGroupPlan group: return HasOperatorSpillCorrelation(group.Input);
                case SqlWindowAggregatePlan window: return HasOperatorSpillCorrelation(window.Input);
                case SqlSequenceScopePlan sequence: return HasOperatorSpillCorrelation(sequence.Input);
                default: return false;
            }
        }
        catch (InsufficientExecutionStackException) { return true; } // Optional eligibility never adds a depth refusal.
    }

    private static bool CanSpillSetOperation(SqlStatementContext statement, SqlExecutionException failure)
        => statement.Session?.Database.Engine.TempSpace is not null
            && failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode;

    private void TryAdmitSetLeft(List<object?[]> left, ref long bytes, SqlSetOperationPlan plan,
        SqlStatementContext statement, CancellationToken token)
    {
        if (SetStages.For(statement.Metrics, plan)?.Pending is not null) { return; }
        try { bytes += AdmitSelectRows(left, token); }
        catch (SqlExecutionException failure) when (CanSpillSetOperation(statement, failure))
        { SetOperandPending.Attach(left, new SetOperandPending(failure), statement.Metrics, plan); }
    }

    // The ordinary helper remains the original async state machine. The permitted
    // helper returns its live cursor only on refusal; the caller then releases its
    // older operands before resuming. No input, projection or conversion is rerun.
    private async Task<List<object?[]>> MaterializePermittedSetOperandAsync(SqlPlan operand,
        IReadOnlyList<SqlBoundExpression> conversions, SqlSetOperationPlan plan,
        SqlStatementContext statement, CancellationToken token, List<object?[]>? destination,
        HashSet<object?[]>? seen)
    {
        long resultBytes = 0;
        SqlSelectMemory retainedBytes = default, seenBytes = default;
        var parent = _subqueryValues;
        var rows = destination ?? new List<object?[]>();
        DatabaseResultSet? result = null;
        IAsyncEnumerator<DatabaseRow>? reader = null;
        try
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            // A refusal returns immediately to the caller, which drains the prefix
            // and resumes separately. The stage cannot change inside this loop.
            var stage = SetStages.For(statement.Metrics, plan)?.Stage;
            stage?.BeginOperand();
            _subqueryValues = parent is null ? null : new SqlSubqueryValues(parent);
            statement.Metrics.BeginStageResult();
            try { result = (DatabaseResultSet)await ExecuteAsync(operand, statement, token).ConfigureAwait(false); }
            finally { statement.Metrics.EndStageResult(); }
            var evaluator = ExecutionEvaluator(_subqueryValues, token);
            try
            {
                resultBytes = result is SqlSpilledResultSet spilled
                    ? spilled.ReserveReader(statement.Metrics, _definitions.StatementMemoryBudget, converting: true)
                    : AdmitSelectResult(result, token);
            }
            catch (SqlExecutionException failure) when (CanSpillSetOperation(statement, failure))
            {
                SetOperandPending.Attach(rows, new(failure, result, null, null, evaluator, conversions), statement.Metrics, plan);
                result = null; return rows;
            }
            reader = result.GetRowsAsync(token).GetAsyncEnumerator(token);
            while (await reader.MoveNextAsync().ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var converted = ConvertSetRow(reader.Current, result.Columns, conversions, plan, evaluator);
                if (stage is not null) { stage.Append(converted, token); continue; }
                if (seen is not null && seen.Contains(converted)) { continue; }
                try
                {
                    if (seen is not null) { RetainSelectRow(ref seenBytes, converted, overhead: 64); seen.Add(converted); }
                    RetainSelectRow(ref retainedBytes, converted); rows.Add(converted);
                }
                catch (SqlExecutionException failure) when (CanSpillSetOperation(statement, failure))
                {
                    SetOperandPending.Attach(rows, new(failure, result, reader, converted, evaluator, conversions, resultBytes), statement.Metrics, plan);
                    resultBytes = 0; result = null; reader = null; return rows;
                }
            }
            if (result is SqlSpilledResultSet) { SqlRowCollector.ObserveBuffer?.Invoke("set-operand-drained", result); }
            return rows;
        }
        catch (Exception failure)
        {
            if (result is SqlSpilledResultSet spilled) { spilled.DisposeAfterFailure(failure); result = null; }
            throw;
        }
        finally
        {
            try { if (reader is not null) { await reader.DisposeAsync().ConfigureAwait(false); } }
            finally
            {
                try
                {
                    try { if (result is not null) { await result.DisposeAsync().ConfigureAwait(false); } }
                    catch (SqlExecutionException) when (result is SqlSpilledResultSet { IsStageResult: true })
                    { /* Storage counted the failed close; completed operand conversion keeps its outcome. */ }
                }
                finally
                {
                    ReleaseSelectMemory(ref retainedBytes); ReleaseSelectMemory(ref seenBytes); ReleaseSelectMemory(ref resultBytes);
                    _subqueryValues = parent;
                }
            }
        }
    }

    private static object?[] ConvertSetRow(DatabaseRow row, IReadOnlyList<DatabaseColumn> columns,
        IReadOnlyList<SqlBoundExpression> conversions, SqlSetOperationPlan plan, SqlExpressionEvaluator evaluator)
    {
        var values = new object?[row.FieldCount];
        for (int i = 0; i < values.Length; i++) { values[i] = SqlBinaryValue.CopyShared(SqlMaterializedRow.ReadValue(row, i, columns[i].Type)); }
        var converted = new object?[values.Length];
        for (int i = 0; i < values.Length; i++)
        { converted[i] = SqlTemporalArithmetic.Promote(evaluator.Evaluate(conversions[i], values), plan.Projections[i].Type); }
        return converted;
    }

    private void StartSetUnionSpill(List<object?[]> rows, HashSet<object?[]>? seen, SqlSetOperationPlan plan,
        SqlStatementContext statement, CancellationToken token, SqlExecutionException? failure = null)
    {
        var stages = SetStages.GetOrCreate(statement.Metrics, plan);
        if (stages.Stage is not null) { return; }
        failure ??= stages.Pending!.Refusal;
        seen?.Clear(); seen?.TrimExcess();
        var stage = new SetOperationSpill(this, plan, statement, failure, union: true, unionSeen: seen);
        stages.Stage = stage;
        stages.Owners.Add(stage);
        for (int i = 0; i < rows.Count; i++) { stage.Append(rows[i], token); rows[i] = []; }
        rows.Clear(); rows.Capacity = 0;
    }

    private async Task<List<object?[]>> ResumeSetOperandAsync(List<object?[]> rows, SqlSetOperationPlan plan,
        SqlStatementContext statement, CancellationToken token)
    {
        var stages = SetStages.For(statement.Metrics, plan)!;
        if (stages.Pending is not { } pending || !ReferenceEquals(stages.PendingRows, rows)) { return rows; }
        stages.Pending = null;
        stages.PendingRows = null;
        try
        {
            var stage = stages.Stage!;
            if (pending.Current is { } current) { stage.Append(current, token); }
            if (pending.Result is not { } result) { return rows; }
            // The base source already completed. Its retained result is released only
            // after the remaining raw rows have been converted, in their original order.
            if (result is SqlSpilledResultSet spilled && pending.ResultBytes == 0)
            { pending.ResultBytes = spilled.ReserveReader(statement.Metrics, _definitions.StatementMemoryBudget, converting: true); }
            pending.Reader ??= result.GetRowsAsync(token).GetAsyncEnumerator(token);
            while (await pending.Reader.MoveNextAsync().ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                stage.Append(ConvertSetRow(pending.Reader.Current, result.Columns, pending.Conversions!, plan, pending.Evaluator!), token);
            }
            return rows;
        }
        catch (Exception failure) { pending.Failure = failure; throw; }
        finally { await pending.CloseAsync(statement.Metrics).ConfigureAwait(false); }
    }

    private async Task<List<object?[]>> SpillSetSidesAsync(List<object?[]> left, List<object?[]>? right,
        SqlSetOperationPlan plan, SqlStatementContext statement, CancellationToken token, SqlExecutionException? failure = null)
    {
        var stages = SetStages.GetOrCreate(statement.Metrics, plan);
        failure ??= stages.Pending!.Refusal;
        var stage = new SetOperationSpill(this, plan, statement, failure, union: false);
        stages.Stage = stage;
        stages.Owners.Add(stage);
        for (int i = 0; i < left.Count; i++) { stage.Append(left[i], token); left[i] = []; }
        left.Clear(); left.Capacity = 0;
        await ResumeSetOperandAsync(left, plan, statement, token).ConfigureAwait(false);
        stage.NextSide(token);
        if (right is null)
        {
            await MaterializePermittedSetOperandAsync(plan.Operands[1].Query, plan.Operands[1].Values,
                plan, statement, token, left, null).ConfigureAwait(false);
            await ResumeSetOperandAsync(left, plan, statement, token).ConfigureAwait(false);
        }
        else
        {
            for (int i = 0; i < right.Count; i++) { stage.Append(right[i], token); right[i] = []; }
            right.Clear(); right.Capacity = 0;
            await ResumeSetOperandAsync(right, plan, statement, token).ConfigureAwait(false);
        }
        return left;
    }

    private static IEnumerable<object?[]> ReadSetRows(List<object?[]> rows, SetOperationSpill? stage, CancellationToken token)
    {
        if (stage is null) { return rows; }
        if (rows.Count != 0) { throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.SetStageRowsRetained); }
        stage.Complete(token); return stage.Read(token);
    }

    // Operands execute serially. Only one cursor can be suspended, and either
    // side can own it. Preserve reverse registration order during unwinding.
    [System.Diagnostics.DebuggerDisplay("SQL set stages")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
    internal sealed class SetStages
    {
        internal readonly List<IDisposable> Owners = [];
        internal SetOperationSpill? Stage;
        internal SetOperandPending? Pending;
        internal List<object?[]>? PendingRows;

        internal static SetStages? For(SqlStatementMetrics metrics, SqlSetOperationPlan plan)
            => metrics.Spill?.Sets?.GetValueOrDefault(plan);

        internal static SetStages GetOrCreate(SqlStatementMetrics metrics, SqlSetOperationPlan plan)
        {
            var sets = metrics.BeginSpill().Sets ??= new(ReferenceEqualityComparer.Instance);
            if (!sets.TryGetValue(plan, out var stages)) { sets.Add(plan, stages = new()); }
            return stages;
        }

        private sealed class DebugView { public DebugView(SetStages value) { } }
    }

    private static void ReleaseSetStages(SqlStatementMetrics metrics, SqlSetOperationPlan plan)
    {
        if (metrics.Spill?.Sets is not { } sets || !sets.Remove(plan, out var stages)) { return; }
        for (int i = stages.Owners.Count - 1; i >= 0; i--) { stages.Owners[i].Dispose(); }
    }

    private static void RecordSetStageFailure(SqlStatementMetrics metrics, SqlSetOperationPlan plan, Exception failure)
    {
        if (SetStages.For(metrics, plan) is not { } stages) { return; }
        foreach (var stage in stages.Owners)
        {
            if (stage is SetOperandPending pending) { pending.Failure = failure; }
            else if (stage is SetOperationSpill spilled) { spilled.Failure = failure; }
        }
    }

    [System.Diagnostics.DebuggerDisplay("SQL set operand continuation")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
    internal sealed class SetOperandPending : IDisposable
    {
        private SqlStatementMetrics? _metrics;
        internal readonly SqlExecutionException Refusal;
        internal DatabaseResultSet? Result;
        internal IAsyncEnumerator<DatabaseRow>? Reader;
        internal object?[]? Current;
        internal readonly SqlExpressionEvaluator? Evaluator;
        internal readonly IReadOnlyList<SqlBoundExpression>? Conversions;
        internal long ResultBytes;
        internal Exception? Failure;
        internal SetOperandPending(SqlExecutionException refusal, DatabaseResultSet? result = null,
            IAsyncEnumerator<DatabaseRow>? reader = null, object?[]? current = null,
            SqlExpressionEvaluator? evaluator = null, IReadOnlyList<SqlBoundExpression>? conversions = null, long resultBytes = 0)
        { Refusal = refusal; Result = result; Reader = reader; Current = current; Evaluator = evaluator; Conversions = conversions; ResultBytes = resultBytes; }
        internal static void Attach(List<object?[]> rows, SetOperandPending pending, SqlStatementMetrics metrics, SqlSetOperationPlan plan)
        {
            var stages = SetStages.GetOrCreate(metrics, plan);
            System.Diagnostics.Debug.Assert(stages.Pending is null);
            pending._metrics = metrics;
            stages.Pending = pending;
            stages.PendingRows = rows;
            stages.Owners.Add(pending);
        }
        internal async ValueTask CloseAsync(SqlStatementMetrics metrics)
        {
            Current = null;
            try
            {
                try { if (Reader is not null) { await Reader.DisposeAsync().ConfigureAwait(false); } }
                finally { if (Result is not null) { await Result.DisposeAsync().ConfigureAwait(false); } }
            }
            catch (Exception cleanup) when (cleanup is StorageTempException or SqlExecutionException or AggregateException)
            { (Failure ?? Refusal).Data["SetOperandCleanup"] = cleanup; }
            finally { Reader = null; Result = null; metrics.ReleasePlainSelectMemory(ResultBytes); ResultBytes = 0; }
        }
        public void Dispose()
        {
            try { CloseAsync(_metrics!).GetAwaiter().GetResult(); }
            catch (Exception cleanup) when (cleanup is StorageTempException or SqlExecutionException or AggregateException)
            { Refusal.Data["SetOperandCleanup"] = cleanup; }
        }
        private sealed class DebugView { public DebugView(SetOperandPending value) { } }
    }
}
