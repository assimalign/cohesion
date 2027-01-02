using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // The key slots lead the completed row, so one frame serves for comparison,
    // HAVING, projection and ordering. A boundary row starts no transitions until
    // the preceding group has been delivered and the consumer still needs it.
    private async Task<DatabaseResult> ExecuteOrderedGroupAsync(SqlGroupPlan plan, SqlReadStrategy strategy,
        IEnumerable<object?[]>? stored, IAsyncEnumerable<object?[]>? joined, SqlStatementContext statement,
        CancellationToken token, SqlDatabaseSession? owner)
    {
        ContainsLike |= plan.Input.ContainsLike;
        var metrics = statement.Metrics;
        var analysis = metrics.IsAnalyzing ? metrics.BeginAnalysisFrame() : null;
        var evaluator = ExecutionEvaluator(_subqueryValues, token);
        var filter = plan.Input is SqlSelectPlan select ? select.Where : ((SqlJoinPlan)plan.Input).Where;
        var calls = plan.Aggregates;
        var order = strategy.SortRemoved ? [] : plan.OrderBy;
        var slots = strategy.Slots!;
        var columns = strategy.ReadColumns!;
        var compare = new Collation[slots.Length];
        for (int i = 0; i < slots.Length; i++)
        {
            var key = plan.Keys[slots[i]];
            compare[i] = key.Collation.Resolve(_subqueryValues);
        }
        var collations = new Collation[calls.Count];
        for (int i = 0; i < calls.Count; i++) { collations[i] = calls[i].Collation.Resolve(_subqueryValues); }
        int start = plan.Keys.Count + calls.Count;
        var frame = new object?[start + plan.Projections.Count];
        long stateBytes = GroupStateBytes(calls), retained = 0;
        SqlSelectMemory keyBytes = default;
        SqlSelectMemory[]? memory = null;
        var previous = strategy.Adjacent is null ? null : new object?[calls.Count];
        var seen = previous is null ? null : new SqlSelectMemory[calls.Count];
        var slotsForCalls = new GroupAggregateSlot[calls.Count];
        GroupAggregateSlot[]? states = null;
        // Avoid constructing an argument frame for an exact decimal already
        // in the form expected by the sole SUM or AVG. Keep its checked reducer.
        int exact = calls is [{ Function: SqlSumFunction { IsFloating: false }, IsBuffered: false,
            Filter: null, Arguments: [SqlBoundColumn column] }] &&
            plan.SourceColumns[column.Ordinal].Type.Type == DatabaseType.Decimal ? column.Ordinal : -1;
        var sum = exact < 0 ? null : (SqlSumFunction)calls[0].Function;
        decimal total = 0;
        long count = 0;
        try
        {
            using var output = new SqlRowCollector(order, _subqueryValues,
                plan.IsDistinct ? null : plan.Limit, plan.IsDistinct ? null : plan.Offset, token,
                metrics, SelectBufferBudget, output: SqlWindowMemory.TakeOutput(_metrics, plan.Projections));
            using var scan = stored?.GetEnumerator();
            await using var join = joined?.GetAsyncEnumerator(token);
            if (output.IsComplete)
            { return FinishCollected(output, plan.Projections, plan.Limit, plan.Offset, plan.IsDistinct, evaluator, token); }
            if (plan.Keys.Count == 0) { Begin(null); }
            while (scan?.MoveNext() ?? await join!.MoveNextAsync().ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var row = scan?.Current ?? join!.Current;
                // Compare the physical leading columns. A WHERE equality can make a
                // projected key equivalent only after filtering. Its source column
                // can change inside a run, so it cannot serve as this lookahead.
                if (states is not null && !SameKey(frame, row, slots, columns, compare))
                {
                    Finish();
                    Release();
                    if (output.IsComplete) { break; }
                }
                if (filter is not null && !evaluator.Matches(filter, row)) { continue; }
                if (states is null) { Begin(row); }
                if (sum is not null)
                {
                    if (row[exact] is decimal number) { total = sum.AddExact(total, number); count++; }
                }
                else { Accumulate(row); }
                if (strategy.SingleRow)
                {
                    Finish();
                    Release();
                    if (output.IsComplete) { break; }
                }
            }
            if (states is not null) { Finish(); Release(); }
            return FinishCollected(output, plan.Projections, plan.Limit, plan.Offset, plan.IsDistinct, evaluator, token);

            void Accumulate(object?[] row)
            {
                for (int i = 0; i < calls.Count; i++)
                {
                    var call = calls[i];
                    if (call.Filter is not null && !evaluator.Matches(call.Filter, row)) { continue; }
                    if (strategy.Adjacent?[i] == true && states![i].Buffer is null)
                    {
                        object? value = evaluator.Evaluate(call.Arguments[0], row);
                        if (value is null && call.Function.NullBehavior == SqlNullBehavior.ReturnsNullOnNullInput)
                        { continue; }
                        if (previous![i] != DBNull.Value &&
                            GroupKeyComparer.EqualCell(previous[i], value, call.ArgumentCollations[0].Resolve(_subqueryValues)))
                        { continue; }
                        ReleaseSelectMemory(ref seen![i]);
                        RetainSelectValue(ref seen[i], value);
                        previous[i] = value;
                    }
                    if (states![i].Buffer is { } buffer)
                    {
                        memory ??= new SqlSelectMemory[3 * calls.Count];
                        AddAggregateInput(buffer, call, collations[i], evaluator, row, token, statement.TransactionStart,
                            null, false, ref retained, _metrics, _definitions.StatementMemoryBudget, memory, i);
                    }
                    else
                    {
                        AddPlainGroupRow(states[i].Accumulator, call, collations[i], evaluator, row, token,
                            statement.TransactionStart, ref retained, ref memory, calls, i);
                    }
                }
            }

            void Begin(object?[]? source)
            {
                for (int i = 0; i < plan.Keys.Count; i++)
                { frame[i] = evaluator.Evaluate(plan.Keys[i].Value, source!, copySharedBinary: true); }
                RetainSelectRow(ref keyBytes, frame);
                ReserveSelectMemory(ref retained, stateBytes);
                if (sum is not null) { total = 0; count = 0; states = []; return; }
                states = CreateGroupStates(calls, collations, _subqueryValues, token, statement.TransactionStart,
                    strategy.Adjacent, slotsForCalls);
                if (previous is not null) { Array.Fill(previous, DBNull.Value); }
            }

            void Finish()
            {
                using var scope = SqlSequenceExecution.Current?.BeginRow();
                if (sum is not null) { frame[plan.Keys.Count] = count == 0 ? null : sum.FinishExact(total, count); }
                for (int i = 0; i < states!.Length; i++)
                {
                    if (states![i].Buffer is { Inputs: not null } state)
                    {
                        var ordered = SortRows(state.Inputs, state.Ordering, evaluator, token);
                        long bytes = AdmitSelectRows(ordered, token);
                        try
                        {
                            foreach (var values in ordered)
                            {
                                token.ThrowIfCancellationRequested();
                                AddPlainAggregateValues(state.Accumulator, calls[i], collations[i], values, token,
                                    statement.TransactionStart, ref retained, ref memory, calls, i);
                            }
                        }
                        finally { ReleaseSelectMemory(ref bytes); }
                    }
                    frame[plan.Keys.Count + i] = calls[i].Finish(states[i].Accumulator, token);
                }
                if (!evaluator.Matches(plan.Having, frame)) { return; }
                for (int i = 0; i < plan.Projections.Count; i++)
                {
                    var projection = plan.Projections[i];
                    frame[start + i] = NormalizeGroupValue(evaluator.Evaluate(projection.Value!, frame,
                        copySharedBinary: true), projection.Type);
                }
                if (strategy is RunningRead progress) { progress.Found++; }
                // OFFSET consumes projected rows, including their sequence calls.
                if (output.SkipSequenceOffset()) { return; }
                var keys = order.Count == 0 ? [] : new object?[order.Count];
                for (int i = 0; i < keys.Length; i++) { keys[i] = evaluator.Evaluate(order[i].Key, frame); }
                output.Add(frame[start..], keys, owner);
            }
        }
        finally
        {
            Release();
            _definitions.ObserveSelectRetention?.Invoke("group-input", true, 0);
            if (analysis is not null)
            {
                metrics.Analysis(plan.Input)!.Candidates += stored is null
                    ? metrics.JoinCandidatePairs - analysis.StartPairs - analysis.ChildPairs
                    : metrics.RecordsExamined - analysis.StartRecords - analysis.ChildRecords;
                metrics.EndAnalysisFrame(analysis);
            }
        }

        void Release()
        {
            if (states is not null)
            {
                foreach (var state in states)
                {
                    SqlArrayAggregateFunction.ReleaseState(state.Accumulator);
                    SqlJsonAggregateFunction.ReleaseState(state.Accumulator);
                }
            }
            states = null;
            Array.Clear(slotsForCalls);
            Array.Clear(frame);
            ReleaseSelectMemory(ref keyBytes);
            ReleaseGroupMemory(memory, ref retained);
            if (seen is not null)
            {
                Array.Clear(previous!);
                for (int i = 0; i < seen.Length; i++) { ReleaseSelectMemory(ref seen[i]); }
            }
        }
    }
}
