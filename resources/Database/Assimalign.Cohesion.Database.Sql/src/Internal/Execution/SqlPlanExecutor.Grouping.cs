using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private Task<DatabaseResult> ExecuteGroupAsync(SqlGroupPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken) => ExecuteGroupAsync(plan, statement, cancellationToken, plan);

    private Task<DatabaseResult> ExecuteGroupAsync(SqlGroupPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlGroupPlan retentionPlan, SqlDatabaseSession? spillOwner = null)
    {
        if (spillOwner is not null && plan.Aggregates.Any(aggregate => aggregate.OrderBy.Count > 0))
        { spillOwner = null; statement = statement.WithoutSession(); }
        if (plan is not SqlGroupingSetsPlan && CanCountFunction(plan))
        { return CountFunctionAsync(plan, statement, cancellationToken); }
        return plan is SqlGroupingSetsPlan grouped ? ExecuteGroupingSetsAsync(grouped, statement, cancellationToken)
            : ExecutePlainGroupAsync(plan, statement, cancellationToken, retentionPlan, spillOwner);
    }

    /// <summary>
    /// Consumes a filtered relation, accumulates one state per group, then applies
    /// HAVING, ordering, projection and pagination to completed groups.
    /// </summary>
    private Task<DatabaseResult> ExecutePlainGroupAsync(SqlGroupPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlGroupPlan? retentionPlan = null, SqlDatabaseSession? spillOwner = null)
        => CanPipelineGroupInput(retentionPlan ?? plan) ? ExecutePipelinedGroupAsync(plan, statement, cancellationToken, spillOwner)
            : ExecuteMaterializedPlainGroupAsync(plan, statement, cancellationToken, spillOwner);

    // The staged body remains the reference path for DML, recursive/window owners and differential tests.
    private async Task<DatabaseResult> ExecuteMaterializedPlainGroupAsync(SqlGroupPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlDatabaseSession? spillOwner = null)
    {
        long retainedBytes = 0, inputBytes = 0;
        HashSpill? hashSpill = null;
        Exception? hashFailure = null;
        HashGroupInput? hashInput = null;
        DatabaseResultSet? input = null;
        SqlSelectMemory keyBytes = default, matchBytes = default;
        SqlSelectMemory[]? aggregateMemory = null;
        try
        {
            input = (DatabaseResultSet)await (RecursiveState is null
                ? spillOwner?.Database.Engine.TempSpace is not null && IsPlainRetentionInput(plan.Input)
                    && (CanPipelineSelectRetention() || SqlWindowMemory.For(_metrics) is not null)
                    ? ExecuteSpillRootAsync(plan.Input, statement, cancellationToken, spillOwner, null,
                        SqlWindowMemory.For(_metrics) is null ? plan : null)
                    : ExecuteAsync(plan.Input, statement, cancellationToken)
                : RecursiveGroupInputAsync(plan, statement, cancellationToken)).ConfigureAwait(false);
            hashInput = input as HashGroupInput;
            _definitions.ObserveSelectRetention?.Invoke("group-input", false,
                input is SqlMaterializedResultSet retainedInput ? retainedInput.Rows.Count : 0);
            inputBytes = AdmitSelectResult(input, cancellationToken);
            if (input is SqlSpilledResultSet spilledInput)
            { inputBytes = spilledInput.ReserveReader(statement.Metrics, _definitions.StatementMemoryBudget, converting: true); }
            var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
            var keys = plan.Keys;
            var aggregates = plan.Aggregates;
            var keyCollations = new Collation[keys.Count];
            for (int i = 0; i < keyCollations.Length; i++)
            {
                keyCollations[i] = keys[i].Collation.Resolve(_subqueryValues);
            }

            // Each aggregate call's input collation, resolved once for the statement: its functions'
            // contexts carry it (MIN and MAX compare text with it).
            var aggregateCollations = new Collation[aggregates.Count];
            for (int i = 0; i < aggregateCollations.Length; i++)
            {
                aggregateCollations[i] = aggregates[i].Collation.Resolve(_subqueryValues);
            }
            var groups = new Dictionary<object?[], GroupAggregateState[]>(new GroupKeyComparer(keyCollations));
            if (keys.Count == 0)
            {
                // The implicit global group exists even on empty input.
                groups.Add([], CreateStates());
            }
            bool observedAdmission = false;
            await foreach (var source in input.GetRowsAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!observedAdmission && groups.Count == 0)
                {
                    observedAdmission = true;
                    ObserveHashSpill?.Invoke("group-admission", _definitions.StatementMemoryBudget - _metrics!.HashMemoryBytes);
                }
                var row = new object?[source.FieldCount];
                for (int i = 0; i < row.Length; i++)
                {
                    row[i] = SqlMaterializedRow.ReadValue(source, i, input.Columns[i].Type);
                }
                var key = keys.Count == 0 ? [] : new object?[keys.Count];
                for (int i = 0; i < key.Length; i++)
                {
                    await PrepareSubqueriesAsync(keys[i].Value, row, statement, cancellationToken).ConfigureAwait(false);
                    key[i] = evaluator.Evaluate(keys[i].Value, row);
                }
                if (!groups.TryGetValue(key, out var states))
                {
                    if (hashSpill is null)
                    {
                        long previousBytes = keyBytes.Bytes;
                        try
                        {
                            RecursiveScratch?.Retain(key);
                            RetainSelectRow(ref keyBytes, key, includeWindow: true);
                            states = CreateStates();
                            groups.Add(key, states);
                        }
                        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode && CanSpillHashGroup(plan, spillOwner))
                        {
                            if (SqlWindowMemory.For(_metrics) is { } window) { SqlWindowInputSpool.RecordRefusal(window, failure); }
                            if (keyBytes.Bytes != previousBytes)
                            {
                                long bytes = keyBytes.RemoveRow(key); keyBytes.Bytes -= bytes;
                                _metrics!.ReleasePlainSelectMemory(bytes);
                            }
                            SqlOperatorSpillRefusal.RecordOutputHandoff(statement.Metrics, failure);
                            hashSpill = new HashSpill(this, spillOwner!, keyCollations, plan, statement, hashInput?.Statement);
                            hashInput?.Relinquish();
                        }
                    }
                    if (states is null)
                    {
                        await AppendHashGroupInputAsync(hashSpill!, key, row, hashSpill!.NextOrdinal(), plan, evaluator, statement, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
                for (int i = 0; i < states.Length; i++)
                {
                    if (aggregates[i].Filter is not null)
                    {
                        // PostgreSQL execExpr.c:3719-3740: reject before arguments, subqueries,
                        // DISTINCT tuples and ordering keys can execute or retain a value.
                        await PrepareSubqueriesAsync(aggregates[i].Filter, row, statement, cancellationToken).ConfigureAwait(false);
                        if (!evaluator.Matches(aggregates[i].Filter, row)) { continue; }
                    }
                    foreach (var argument in aggregates[i].Arguments)
                    {
                        await PrepareSubqueriesAsync(argument, row, statement, cancellationToken).ConfigureAwait(false);
                    }
                    foreach (var ordering in aggregates[i].OrderBy)
                    {
                        await PrepareSubqueriesAsync(ordering.Key, row, statement, cancellationToken).ConfigureAwait(false);
                    }
                    var state = states[i];
                    if (state.Inputs is null && state.Distinct is null)
                    {
                        AddPlainGroupRow(state, aggregates[i], aggregateCollations[i], evaluator, row, cancellationToken, statement.TransactionStart, ref retainedBytes, ref aggregateMemory, aggregates, i);
                    }
                    else
                    {
                        if (ChargesAdditionalSelectBuffers) { aggregateMemory ??= new SqlSelectMemory[3 * aggregates.Count]; }
                        AddAggregateInput(state, aggregates[i], aggregateCollations[i], evaluator, row, cancellationToken,
                            statement.TransactionStart, RecursiveScratch, RecursiveScratch is not null, ref retainedBytes, ChargesAdditionalSelectBuffers ? _metrics : null,
                            _definitions.StatementMemoryBudget, aggregateMemory, i, _isDml ? SkipDmlSourceReservation : null);
                    }
                }
            }

            if (input is SqlSpilledResultSet) { ReleaseSelectMemory(ref inputBytes); }
            if (input is HashGroupInput stagedInput) { stagedInput.Consumed(); }
            ObserveHashSpill?.Invoke("groups-live", groups.Count);
            if (hashSpill is not null)
            {
                hashSpill!.EmitGroups(groups, cancellationToken);
                groups.Clear(); groups.TrimExcess();
                if (input is SqlMaterializedResultSet materializedInput) { materializedInput.ClearRows(); ReleaseSelectMemory(ref inputBytes); }
                ReleaseSelectMemory(ref keyBytes); ReleaseGroupMemory(aggregateMemory, ref retainedBytes); aggregateMemory = null;
                return await FinishHashGroupAsync(hashSpill!, plan, evaluator, statement, cancellationToken).ConfigureAwait(false);
            }

            int projectionStart = keys.Count + aggregates.Count;
            var matches = new List<object?[]>();
            var sequenceOrdering = !plan.IsDistinct && plan.OrderBy is not SqlDistinctOnOrdering && HasSequenceProjection(plan.Projections)
                ? OrderingOutputSlots(plan.OrderBy, projectionStart) : null;
            bool deferredSequence = sequenceOrdering is not null && plan.OrderBy.Count > 0 && !OrderingUsesSequence(plan.Projections, sequenceOrdering);
            bool correlatedOrdering = _subqueryValues is { HasCorrelatedQueries: true } && plan.OrderBy.Count > 0;
            using var collected = new SqlRowCollector(plan.OrderBy, _subqueryValues,
                plan.IsDistinct ? null : plan.Limit, plan.IsDistinct ? null : plan.Offset, cancellationToken, statement.Metrics, SelectBufferBudget);
            Collation[]? projectionCollations = null;
            foreach (var (key, states) in groups)
            {
                using var rowScope = SqlSequenceExecution.Current?.BeginRow();
                cancellationToken.ThrowIfCancellationRequested();
                if (!deferredSequence && !correlatedOrdering && collected.IsComplete) { break; }
                var row = new object?[projectionStart + plan.Projections.Count];
                key.CopyTo(row, 0);
                for (int i = 0; i < states.Length; i++)
                {
                    // Once per group, the implicit empty group included.
                    var state = states[i];
                    if (state.Inputs is not null)
                    {
                        var ordered = SortRows(state.Inputs, state.Ordering, evaluator, cancellationToken);
                        long orderedBytes = AdmitSelectRows(ordered, cancellationToken, includeWindow: true);
                        if (ChargesAdditionalSelectBuffers && aggregates[i].Function is SqlStringAggregateFunction)
                        { state.StringLength = 0; state.HasString = false; }
                        try
                        {
                            foreach (var values in ordered)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                AddPlainAggregateValues(state, aggregates[i], aggregateCollations[i], values, cancellationToken, statement.TransactionStart, ref retainedBytes, ref aggregateMemory, aggregates, i);
                            }
                        }
                        finally { ReleaseSelectMemory(ref orderedBytes); }
                    }
                    row[key.Length + i] = aggregates[i].Finish(state.Accumulator, cancellationToken);
                }
                await PrepareSubqueriesAsync(plan.Having, row, statement, cancellationToken).ConfigureAwait(false);
                if (!evaluator.Matches(plan.Having, row))
                {
                    continue;
                }
                if (deferredSequence) { var retained = row[..projectionStart]; RecursiveScratch?.Retain(retained); RetainSelectRow(ref matchBytes, retained, includeWindow: true); matches.Add(retained); continue; }
                for (int i = 0; i < plan.Projections.Count; i++)
                {
                    await PrepareSubqueriesAsync(plan.Projections[i].Value, row, statement, cancellationToken).ConfigureAwait(false);
                    row[projectionStart + i] = NormalizeGroupValue(
                        evaluator.Evaluate(plan.Projections[i].Value!, row, copySharedBinary: true), plan.Projections[i].Type);
                }
                if (sequenceOrdering is not null && collected.SkipSequenceOffset()) { continue; }
                if (correlatedOrdering) { RecursiveScratch?.Retain(row); RetainSelectRow(ref matchBytes, row, includeWindow: true); matches.Add(row); }
                else
                {
                    if (plan.IsDistinct)
                    {
                        projectionCollations = CaptureProjectionCollations(plan.Projections, evaluator, projectionCollations, cancellationToken);
                    }
                    var orderingKeys = plan.OrderBy.Count == 0 ? Array.Empty<object?>() : new object?[plan.OrderBy.Count];
                    for (int i = 0; i < orderingKeys.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        orderingKeys[i] = evaluator.Evaluate(plan.OrderBy[i].Key, row);
                    }
                    collected.Add(row[projectionStart..], orderingKeys, spillOwner);
                }
            }
            if (deferredSequence)
            {
                return await MaterializeSequenceSelectAsync(matches, plan.Projections, plan.OrderBy, plan.Limit, plan.Offset,
                    evaluator, statement, cancellationToken, null, sequenceOrdering!).ConfigureAwait(false);
            }
            if (correlatedOrdering)
            {
                var output = plan.Projections.Select((projection, i) => projection with
                {
                    Value = new SqlBoundSlot(projectionStart + i),
                    ColumnOrdinal = null,
                }).ToArray();
                return await MaterializeCorrelatedSelectAsync(matches, output, plan.OrderBy, plan.Limit, plan.Offset,
                    plan.IsDistinct, evaluator, statement, cancellationToken).ConfigureAwait(false);
            }
            if (collected.HasSpilled)
            {
                groups.Clear(); groups.TrimExcess();
                if (input is SqlMaterializedResultSet consumed) { consumed.ClearRows(); ReleaseSelectMemory(ref inputBytes); }
                ReleaseSelectMemory(ref keyBytes); ReleaseGroupMemory(aggregateMemory, ref retainedBytes); aggregateMemory = null;
            }
            return FinishCollected(collected, plan.Projections, plan.Limit, plan.Offset,
                plan.IsDistinct, evaluator, cancellationToken, projectionCollations);

            // One accumulator per group, per aggregate call, per statement, owned here and never shared.
            GroupAggregateState[] CreateStates()
            {
                RecursiveScratch?.Reserve(128L + 128L * aggregates.Count);
                if (ChargesAdditionalSelectBuffers) { ReserveSelectMemory(ref retainedBytes, PlainGroupStateBytes(aggregates), includeWindow: true); }
                var states = new GroupAggregateState[aggregates.Count];
                for (int i = 0; i < states.Length; i++)
                {
                    var aggregate = aggregates[i];
                    var accumulator = aggregate.Function.CreateAccumulator(
                        new SqlFunctionContext(aggregate.Database, aggregateCollations[i], cancellationToken, statement.TransactionStart));
                    states[i] = ChargesAdditionalSelectBuffers && aggregate.Function is SqlExtremumFunction
                        ? new ExtremumGroupAggregateState(accumulator, aggregate, _subqueryValues)
                        : new GroupAggregateState(accumulator, aggregate, _subqueryValues);
                }

                return states;
            }
        }
        catch (Exception failure) { hashFailure = failure; if (hashInput is not null) { hashInput.Failure = failure; } throw; }
        finally
        {
            try { if (input is not null) { await input.DisposeAsync().ConfigureAwait(false); } }
            finally
            {
                ReleaseSelectMemory(ref inputBytes); ReleaseSelectMemory(ref keyBytes); ReleaseSelectMemory(ref matchBytes); ReleaseGroupMemory(aggregateMemory, ref retainedBytes);
                hashSpill?.Dispose(hashFailure);
            }
        }
    }

    private async Task<DatabaseResult> ExecutePipelinedGroupAsync(SqlGroupPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlDatabaseSession? spillOwner = null)
    {
        long retainedBytes = 0;
        HashSpill? hashSpill = null;
        Exception? hashFailure = null;
        SqlSelectMemory keyBytes = default, matchBytes = default;
        SqlSelectMemory[]? aggregateMemory = null;
        bool drainInput = true;
        try
        {
            await using var inputRows = EnumerateGroupInputAsync(plan, statement, cancellationToken, spillOwner).GetAsyncEnumerator(cancellationToken);
            try
            {
                var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
                var keys = plan.Keys;
                var aggregates = plan.Aggregates;
                var keyCollations = new Collation[keys.Count];
                for (int i = 0; i < keyCollations.Length; i++)
                {
                    keyCollations[i] = keys[i].Collation.Resolve(_subqueryValues);
                }

                // Each aggregate call's input collation, resolved once for the statement: its functions'
                // contexts carry it (MIN and MAX compare text with it).
                var aggregateCollations = new Collation[aggregates.Count];
                for (int i = 0; i < aggregateCollations.Length; i++)
                {
                    aggregateCollations[i] = aggregates[i].Collation.Resolve(_subqueryValues);
                }
                var groups = new Dictionary<object?[], GroupAggregateState[]>(new GroupKeyComparer(keyCollations));
                if (keys.Count == 0)
                {
                    // The implicit global group exists even on empty input.
                    groups.Add([], CreateStates());
                }
                while (await inputRows.MoveNextAsync().ConfigureAwait(false))
                {
                    var row = inputRows.Current;
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = keys.Count == 0 ? [] : new object?[keys.Count];
                    for (int i = 0; i < key.Length; i++)
                    {
                        await PrepareSubqueriesAsync(keys[i].Value, row, statement, cancellationToken).ConfigureAwait(false);
                        key[i] = evaluator.Evaluate(keys[i].Value, row);
                    }
                    if (!groups.TryGetValue(key, out var states))
                    {
                        if (hashSpill is null)
                        {
                            long previousBytes = keyBytes.Bytes;
                            try
                            {
                                RecursiveScratch?.Retain(key);
                                RetainSelectRow(ref keyBytes, key, includeWindow: true);
                                states = CreateStates();
                                groups.Add(key, states);
                            }
                            catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode && CanSpillHashGroup(plan, spillOwner))
                            {
                                if (keyBytes.Bytes != previousBytes)
                                {
                                    long bytes = keyBytes.RemoveRow(key); keyBytes.Bytes -= bytes;
                                    _metrics!.ReleasePlainSelectMemory(bytes);
                                }
                                SqlOperatorSpillRefusal.RecordOutputHandoff(statement.Metrics, failure);
                                hashSpill = new HashSpill(this, spillOwner!, keyCollations, plan, statement);
                            }
                        }
                        if (states is null)
                        {
                            await AppendHashGroupInputAsync(hashSpill!, key, row, hashSpill!.NextOrdinal(), plan, evaluator, statement, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                    }
                    for (int i = 0; i < states.Length; i++)
                    {
                        if (aggregates[i].Filter is not null)
                        {
                            // PostgreSQL execExpr.c:3719-3740: reject before arguments, subqueries,
                            // DISTINCT tuples and ordering keys can execute or retain a value.
                            await PrepareSubqueriesAsync(aggregates[i].Filter, row, statement, cancellationToken).ConfigureAwait(false);
                            if (!evaluator.Matches(aggregates[i].Filter, row)) { continue; }
                        }
                        foreach (var argument in aggregates[i].Arguments)
                        {
                            await PrepareSubqueriesAsync(argument, row, statement, cancellationToken).ConfigureAwait(false);
                        }
                        foreach (var ordering in aggregates[i].OrderBy)
                        {
                            await PrepareSubqueriesAsync(ordering.Key, row, statement, cancellationToken).ConfigureAwait(false);
                        }
                        var state = states[i];
                        if (state.Inputs is null && state.Distinct is null)
                        {
                            AddPlainGroupRow(state, aggregates[i], aggregateCollations[i], evaluator, row, cancellationToken, statement.TransactionStart, ref retainedBytes, ref aggregateMemory, aggregates, i);
                        }
                        else
                        {
                            if (ChargesAdditionalSelectBuffers) { aggregateMemory ??= new SqlSelectMemory[3 * aggregates.Count]; }
                            AddAggregateInput(state, aggregates[i], aggregateCollations[i], evaluator, row, cancellationToken,
                            statement.TransactionStart, RecursiveScratch, RecursiveScratch is not null, ref retainedBytes, ChargesAdditionalSelectBuffers ? _metrics : null, _definitions.StatementMemoryBudget, aggregateMemory, i);
                        }
                    }
                }

                ObserveHashSpill?.Invoke("groups-live", groups.Count);
                if (hashSpill is not null)
                {
                    hashSpill!.EmitGroups(groups, cancellationToken);
                    groups.Clear(); groups.TrimExcess();
                    ReleaseSelectMemory(ref keyBytes); ReleaseGroupMemory(aggregateMemory, ref retainedBytes); aggregateMemory = null;
                    return await FinishHashGroupAsync(hashSpill!, plan, evaluator, statement, cancellationToken).ConfigureAwait(false);
                }

                int projectionStart = keys.Count + aggregates.Count;
                var matches = new List<object?[]>();
                var sequenceOrdering = !plan.IsDistinct && plan.OrderBy is not SqlDistinctOnOrdering && HasSequenceProjection(plan.Projections)
                    ? OrderingOutputSlots(plan.OrderBy, projectionStart) : null;
                bool deferredSequence = sequenceOrdering is not null && plan.OrderBy.Count > 0 && !OrderingUsesSequence(plan.Projections, sequenceOrdering);
                bool correlatedOrdering = _subqueryValues is { HasCorrelatedQueries: true } && plan.OrderBy.Count > 0;
                using var collected = new SqlRowCollector(plan.OrderBy, _subqueryValues,
                    plan.IsDistinct ? null : plan.Limit, plan.IsDistinct ? null : plan.Offset, cancellationToken, statement.Metrics, SelectBufferBudget);
                Collation[]? projectionCollations = null;
                foreach (var (key, states) in groups)
                {
                    using var rowScope = SqlSequenceExecution.Current?.BeginRow();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!deferredSequence && !correlatedOrdering && collected.IsComplete) { break; }
                    var row = new object?[projectionStart + plan.Projections.Count];
                    key.CopyTo(row, 0);
                    for (int i = 0; i < states.Length; i++)
                    {
                        // Once per group, the implicit empty group included.
                        var state = states[i];
                        if (state.Inputs is not null)
                        {
                            var ordered = SortRows(state.Inputs, state.Ordering, evaluator, cancellationToken);
                            long orderedBytes = AdmitSelectRows(ordered, cancellationToken, includeWindow: true);
                            if (ChargesAdditionalSelectBuffers && aggregates[i].Function is SqlStringAggregateFunction)
                            { state.StringLength = 0; state.HasString = false; }
                            try
                            {
                                foreach (var values in ordered)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    AddPlainAggregateValues(state, aggregates[i], aggregateCollations[i], values, cancellationToken, statement.TransactionStart, ref retainedBytes, ref aggregateMemory, aggregates, i);
                                }
                            }
                            finally { ReleaseSelectMemory(ref orderedBytes); }
                        }
                        row[key.Length + i] = aggregates[i].Finish(state.Accumulator, cancellationToken);
                    }
                    await PrepareSubqueriesAsync(plan.Having, row, statement, cancellationToken).ConfigureAwait(false);
                    if (!evaluator.Matches(plan.Having, row))
                    {
                        continue;
                    }
                    if (deferredSequence) { var retained = row[..projectionStart]; RecursiveScratch?.Retain(retained); RetainSelectRow(ref matchBytes, retained, includeWindow: true); matches.Add(retained); continue; }
                    for (int i = 0; i < plan.Projections.Count; i++)
                    {
                        await PrepareSubqueriesAsync(plan.Projections[i].Value, row, statement, cancellationToken).ConfigureAwait(false);
                        row[projectionStart + i] = NormalizeGroupValue(
                            evaluator.Evaluate(plan.Projections[i].Value!, row, copySharedBinary: true), plan.Projections[i].Type);
                    }
                    if (sequenceOrdering is not null && collected.SkipSequenceOffset()) { continue; }
                    if (correlatedOrdering) { RecursiveScratch?.Retain(row); RetainSelectRow(ref matchBytes, row, includeWindow: true); matches.Add(row); }
                    else
                    {
                        if (plan.IsDistinct)
                        {
                            projectionCollations = CaptureProjectionCollations(plan.Projections, evaluator, projectionCollations, cancellationToken);
                        }
                        var orderingKeys = plan.OrderBy.Count == 0 ? Array.Empty<object?>() : new object?[plan.OrderBy.Count];
                        for (int i = 0; i < orderingKeys.Length; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            orderingKeys[i] = evaluator.Evaluate(plan.OrderBy[i].Key, row);
                        }
                        collected.Add(row[projectionStart..], orderingKeys, spillOwner);
                    }
                }
                if (deferredSequence)
                {
                    return await MaterializeSequenceSelectAsync(matches, plan.Projections, plan.OrderBy, plan.Limit, plan.Offset,
                        evaluator, statement, cancellationToken, null, sequenceOrdering!).ConfigureAwait(false);
                }
                if (correlatedOrdering)
                {
                    var output = plan.Projections.Select((projection, i) => projection with
                    {
                        Value = new SqlBoundSlot(projectionStart + i),
                        ColumnOrdinal = null,
                    }).ToArray();
                    return await MaterializeCorrelatedSelectAsync(matches, output, plan.OrderBy, plan.Limit, plan.Offset,
                        plan.IsDistinct, evaluator, statement, cancellationToken).ConfigureAwait(false);
                }
                if (collected.HasSpilled)
                {
                    groups.Clear(); groups.TrimExcess();
                    ReleaseSelectMemory(ref keyBytes); ReleaseGroupMemory(aggregateMemory, ref retainedBytes); aggregateMemory = null;
                }
                return FinishCollected(collected, plan.Projections, plan.Limit, plan.Offset,
                    plan.IsDistinct, evaluator, cancellationToken, projectionCollations);

                // One accumulator per group, per aggregate call, per statement, owned here and never shared.
                GroupAggregateState[] CreateStates()
                {
                    RecursiveScratch?.Reserve(128L + 128L * aggregates.Count);
                    if (ChargesAdditionalSelectBuffers) { ReserveSelectMemory(ref retainedBytes, PlainGroupStateBytes(aggregates), includeWindow: true); }
                    var states = new GroupAggregateState[aggregates.Count];
                    for (int i = 0; i < states.Length; i++)
                    {
                        var aggregate = aggregates[i];
                        var accumulator = aggregate.Function.CreateAccumulator(
                            new SqlFunctionContext(aggregate.Database, aggregateCollations[i], cancellationToken, statement.TransactionStart));
                        states[i] = ChargesAdditionalSelectBuffers && aggregate.Function is SqlExtremumFunction
                            ? new ExtremumGroupAggregateState(accumulator, aggregate, _subqueryValues)
                            : new GroupAggregateState(accumulator, aggregate, _subqueryValues);
                    }

                    return states;
                }
            }
            catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
            { drainInput = false; throw; }
            finally
            {
                // Base completed this input before any key/transition could fail. Preserve its
                // predicate calls and visits on consumer failure; cancellation still disposes it.
                if (drainInput) { while (await inputRows.MoveNextAsync().ConfigureAwait(false)) { } }
            }
        }
        catch (Exception failure) { hashFailure = failure; throw; }
        finally
        {
            ReleaseSelectMemory(ref keyBytes); ReleaseSelectMemory(ref matchBytes); ReleaseGroupMemory(aggregateMemory, ref retainedBytes);
            hashSpill?.Dispose(hashFailure);
        }
    }

    // Three owners per aggregate position span all groups: DISTINCT, ordered inputs,
    // and native extrema. Group cardinality must not multiply a shared payload.
    private void ReleaseGroupMemory(SqlSelectMemory[]? aggregateMemory, ref long reserved)
    {
        ReleaseSelectMemory(ref reserved);
        if (aggregateMemory is null) { return; }
        for (int i = 0; i < aggregateMemory.Length; i++) { aggregateMemory[i].Clear(); }
    }

    private static long PlainGroupStateBytes(IReadOnlyList<SqlGroupAggregate> aggregates)
    {
        long bytes = 128;
        for (int index = 0; index < aggregates.Count; index++)
        {
            var aggregate = aggregates[index];
            bytes += aggregate.Call.Quantifier == Language.SqlSetQuantifier.Distinct || aggregate.OrderBy.Count > 0
                ? 320L + 128L * aggregate.OrderBy.Count + 32L * aggregate.ArgumentCollations.Count : 128L;
        }
        return bytes;
    }

    // Replay alone charges the measured native state; input retains the original admission boundary.
    private static long HashGroupStateBytes(IReadOnlyList<SqlGroupAggregate> aggregates)
    {
        long bytes = 128;
        for (int index = 0; index < aggregates.Count; index++)
        {
            var aggregate = aggregates[index];
            // Marginal live-heap tests include the wrapper, native accumulator, retained
            // scalar box and array slot. Extrema also mirror their current value here.
            bytes += aggregate.Function is SqlExtremumFunction ? 256L : aggregate.Function is SqlSumFunction ? 144L : 128L;
            if (aggregate.Call.Quantifier == Language.SqlSetQuantifier.Distinct || aggregate.OrderBy.Count > 0)
            { bytes += 192L + 128L * aggregate.OrderBy.Count + 32L * aggregate.ArgumentCollations.Count; }
        }
        return bytes;
    }

    // DISTINCT belongs to the executor so an application's accumulator sees the same
    // coerced SQL equivalence classes as built-ins. Ordered calls retain only distinct
    // tuples when requested, choosing their first representative in stable sorted order.
    [global::System.Diagnostics.DebuggerDisplay("GroupAggregateState")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.GroupAggregateState.DebugView))]
    private class GroupAggregateState
    {
        internal readonly SqlAggregateAccumulator Accumulator;
        internal readonly Dictionary<object?[], object?[]>? Distinct;
        internal readonly List<object?[]>? Inputs;
        internal readonly IReadOnlyList<SqlBoundOrdering> Ordering;
        internal long StringLength;
        internal bool HasString;
        private int _longestDelimiter;

        internal void CheckOrderedLength(object?[] tuple)
        {
            // The first sorted value omits its own delimiter. While buffering,
            // only the length excluding the longest delimiter is guaranteed.
            // The accumulator checks the exact length in sorted order.
            int delimiter = tuple.Length == 1 ? 0 : ((string?)tuple[1])?.Length ?? 0;
            _longestDelimiter = Math.Max(_longestDelimiter, delimiter);
            StringLength += ((string)tuple[0]!).Length + (long)delimiter;
            SqlBuiltinScalarFunction.CheckLength(StringLength - _longestDelimiter);
        }

        internal GroupAggregateState(SqlAggregateAccumulator accumulator, SqlGroupAggregate aggregate, SqlSubqueryValues? subqueries)
        {
            Accumulator = accumulator;
            if (aggregate.Call.Quantifier == Language.SqlSetQuantifier.Distinct)
            {
                Distinct = new(new GroupKeyComparer(aggregate.ArgumentCollations.Select(collation => collation.Resolve(subqueries)).ToArray()));
            }
            Ordering = aggregate.OrderBy.Count == 0 ? [] : aggregate.OrderBy.Select((key, i) => key with { Key = new SqlBoundSlot(aggregate.Arguments.Length + i) }).ToArray();
            // PostgreSQL sorts DISTINCT aggregate arguments even without
            // an explicit ordering. Reuse the evaluated argument for that key.
            if (Ordering.Count == 0 && Distinct is not null && aggregate.Function is SqlArrayAggregateFunction)
            { Ordering = [new SqlBoundOrdering(new SqlBoundSlot(0), false, false, aggregate.ArgumentCollations[0])]; }
            if (Ordering.Count > 0) { Inputs = new List<object?[]>(); }
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.GroupAggregateState value)
            {
                _ = value;
            }
        }
    }

    // The value mirrors the native accumulator's current extreme. No previous value
    // survives replacement. Other aggregate states keep their original layout.
    private sealed class ExtremumGroupAggregateState : GroupAggregateState
    {
        internal SqlValue Value;

        internal ExtremumGroupAggregateState(SqlAggregateAccumulator accumulator, SqlGroupAggregate aggregate, SqlSubqueryValues? subqueries)
            : base(accumulator, aggregate, subqueries) { }
    }

    private static long AddAggregateInput(GroupAggregateState state, SqlGroupAggregate aggregate, Collation collation,
        SqlExpressionEvaluator evaluator, object?[] source, CancellationToken cancellationToken, DateTimeOffset transactionTimestamp,
        SqlWindowMemory? windowMemory = null, bool retainDistinct = false)
    {
        long reserved = 0;
        return AddAggregateInput(state, aggregate, collation, evaluator, source, cancellationToken, transactionTimestamp,
            windowMemory, retainDistinct, ref reserved, null, 0);
    }

    private static long AddAggregateInput(GroupAggregateState state, SqlGroupAggregate aggregate, Collation collation,
        SqlExpressionEvaluator evaluator, object?[] source, CancellationToken cancellationToken, DateTimeOffset transactionTimestamp,
        SqlWindowMemory? windowMemory, bool retainDistinct, ref long reserved, SqlStatementMetrics? metrics, long budget,
        SqlSelectMemory[]? aggregateMemory = null, int aggregateIndex = 0, Func<string, SqlStatementMetrics, bool>? skip = null)
    {
        var values = new SqlValue[aggregate.Arguments.Length];
        EvaluateArguments(aggregate, evaluator, source, values);
        var tuple = values.Select(value => SqlBinaryValue.CopyShared(value.ToObject())).ToArray();
        var row = new object?[tuple.Length + aggregate.OrderBy.Count];
        tuple.CopyTo(row, 0);
        for (int i = 0; i < aggregate.OrderBy.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            row[tuple.Length + i] = evaluator.Evaluate(aggregate.OrderBy[i].Key, source, copySharedBinary: true);
        }
        // Keys are input expressions even for rows the transition function skips.
        if (aggregate.Function.NullBehavior == SqlNullBehavior.ReturnsNullOnNullInput && values.Any(value => value.IsNull) ||
            aggregate.Function is SqlStringAggregateFunction && values[0].IsNull) { return 0; }
        if (state.Distinct is not null)
        {
            bool chargeDistinct = metrics is not null && skip?.Invoke("aggregate-distinct", metrics) != true;
            if (state.Distinct.TryGetValue(tuple, out var previous))
            {
                // Same tuple, but possibly a different spelling under its collation. Keep
                // the representative occurring first under the independently collated keys.
                if (state.Inputs is not null && CompareAggregateInputs(row, previous, aggregate, evaluator, cancellationToken) < 0)
                {
                    bool distinctWide = false, inputWide = false;
                    long distinctDifference = chargeDistinct ? aggregateMemory![3 * aggregateIndex].ReplacementBytes(row, [], previous, [], out distinctWide) : 0;
                    long inputDifference = metrics is null || skip?.Invoke("aggregate-ordered", metrics) == true ? 0
                        : aggregateMemory![3 * aggregateIndex + 1].ReplacementBytes(row, [], previous, [], out inputWide);
                    long difference = distinctDifference + inputDifference;
                    if (difference > 0 && metrics is not null) { metrics.ReservePlainSelectMemory(difference, budget); reserved += difference; }
                    if (metrics is not null)
                    {
                        if (distinctWide || aggregateMemory![3 * aggregateIndex].HasWideCells)
                        { aggregateMemory![3 * aggregateIndex].Replace(row, [], previous, []); }
                        if (inputWide || aggregateMemory![3 * aggregateIndex + 1].HasWideCells)
                        { aggregateMemory![3 * aggregateIndex + 1].Replace(row, [], previous, []); }
                    }
                    row.CopyTo(previous, 0);
                    if (difference < 0 && metrics is not null) { metrics.ReleasePlainSelectMemory(-difference); reserved += difference; }
                }
                return 0;
            }
            if (retainDistinct)
            { windowMemory!.Retain(tuple); windowMemory.Retain(row); windowMemory.Reserve(64); }
            if (chargeDistinct)
            {
                long charge = aggregateMemory![3 * aggregateIndex].EntryBytes(tuple, row, out bool wide, 64);
                metrics!.ReservePlainSelectMemory(charge, budget); reserved += charge;
                if (wide) { aggregateMemory![3 * aggregateIndex].AddRow(tuple); aggregateMemory![3 * aggregateIndex].AddRow(row); }
            }
            state.Distinct.Add(tuple, row);
        }
        if (state.Inputs is null)
        {
            long credit = AdmitNativeAggregateState(state, aggregate, collation, values, cancellationToken, ref reserved, metrics, budget, ref aggregateMemory, null, aggregateIndex, skip);
            state.Accumulator.AddResolved(new SqlArguments(values, aggregate.Database, collation, cancellationToken, transactionTimestamp));
            if (credit != 0) { metrics!.ReleasePlainSelectMemory(credit); reserved -= credit; }
            return 0;
        }
        if (aggregate.Function is SqlStringAggregateFunction)
        {
            state.CheckOrderedLength(tuple);
        }
        if (state is SpilledOrderedFrame frame) { frame.Add(row); return 0; }
        // Charge the evaluated payload, including computed keys, before the buffer owns it.
        // Allow for list growth, stable-sort tuples/indexes and the sort's key arrays.
        long bytes = windowMemory is null ? 0 : 128L + row.Length * 16L + SqlHashJoinTable.RowBytes(row);
        windowMemory?.Reserve(bytes);
        if (metrics is not null && skip?.Invoke("aggregate-ordered", metrics) != true)
        {
            long charge = aggregateMemory![3 * aggregateIndex + 1].RowBytes(row, out bool wide);
            metrics.ReservePlainSelectMemory(charge, budget); reserved += charge;
            if (wide) { aggregateMemory![3 * aggregateIndex + 1].AddRow(row); }
        }
        state.Inputs.Add(row);
        return bytes;
    }

    private void AddPlainGroupRow(GroupAggregateState state, SqlGroupAggregate aggregate, Collation collation,
        SqlExpressionEvaluator evaluator, object?[] row, CancellationToken cancellationToken, DateTimeOffset timestamp, ref long reserved,
        ref SqlSelectMemory[]? aggregateMemory, IReadOnlyList<SqlGroupAggregate>? aggregates, int aggregateIndex)
    {
        if (!ChargesAdditionalSelectBuffers || aggregate.Function is not (SqlExtremumFunction or SqlStringAggregateFunction))
        { AddRow(state.Accumulator, aggregate, collation, evaluator, row, cancellationToken, timestamp); return; }
        SqlValueBuffer buffer = default;
        Span<SqlValue> values = buffer[..aggregate.Arguments.Length];
        EvaluateArguments(aggregate, evaluator, row, values);
        long credit = AdmitNativeAggregateState(state, aggregate, collation, values, cancellationToken, ref reserved, _metrics, _definitions.StatementMemoryBudget,
            ref aggregateMemory, aggregates, aggregateIndex, _isDml ? SkipDmlSourceReservation : null);
        state.Accumulator.AddResolved(new SqlArguments(values, aggregate.Database, collation, cancellationToken, timestamp));
        if (credit != 0) { _metrics!.ReleasePlainSelectMemory(credit); reserved -= credit; }
    }

    private static long AdmitNativeAggregateState(GroupAggregateState state, SqlGroupAggregate aggregate, Collation collation,
        ReadOnlySpan<SqlValue> values, CancellationToken cancellationToken, ref long reserved, SqlStatementMetrics? metrics, long budget,
        ref SqlSelectMemory[]? aggregateMemory, IReadOnlyList<SqlGroupAggregate>? aggregates, int aggregateIndex,
        Func<string, SqlStatementMetrics, bool>? skip = null)
    {
        if (metrics is null || aggregate.Function is not (SqlExtremumFunction or SqlStringAggregateFunction)) { return 0; }
        if (values[0].IsNull) { return 0; }
        long credit = 0;
        if (aggregate.Function is SqlExtremumFunction)
        {
            if (skip?.Invoke("aggregate-extremum", metrics) == true) { return 0; }
            var extreme = (ExtremumGroupAggregateState)state;
            var previous = extreme.Value;
            if (previous.IsNull || Math.Sign(SqlValue.Compare(values[0], previous, collation)) == (aggregate.Function.Name == "MAX" ? 1 : -1))
            {
                long currentPayload = PayloadBytes(values[0], out long currentRaw);
                long previousPayload = PayloadBytes(previous, out long previousRaw);
                long difference = currentPayload - previousPayload;
                bool wide = currentRaw >= SqlSelectMemory.WideValueThreshold || previousRaw >= SqlSelectMemory.WideValueThreshold;
                if (wide)
                {
                    aggregateMemory ??= new SqlSelectMemory[3 * aggregates!.Count];
                    ref var memory = ref aggregateMemory[3 * aggregateIndex + 2];
                    long incoming = currentRaw >= SqlSelectMemory.WideValueThreshold ? memory.ValueBytes(values[0].ToObject(), out _) : currentPayload;
                    long leaving = previousRaw >= SqlSelectMemory.WideValueThreshold ? memory.LastValueBytes(previous.ToObject()!) : previousPayload;
                    // The group's fixed state already includes the 32-byte value ABI.
                    if (currentRaw >= SqlSelectMemory.WideValueThreshold && incoming != 0) { incoming -= 32; }
                    if (previousRaw >= SqlSelectMemory.WideValueThreshold && leaving != 0) { leaving -= 32; }
                    difference = incoming - leaving;
                }
                if (difference > 0) { metrics.ReservePlainSelectMemory(difference, budget); reserved += difference; }
                else if (difference < 0) { credit = -difference; }
                if (wide)
                {
                    ref var memory = ref aggregateMemory![3 * aggregateIndex + 2];
                    if (previousRaw >= SqlSelectMemory.WideValueThreshold) { memory.RemoveValue(previous.ToObject()!); }
                    if (currentRaw >= SqlSelectMemory.WideValueThreshold) { memory.AddValue(values[0].ToObject()!); }
                }
                extreme.Value = values[0];
            }
        }
        else
        {
            long characters = ((string)values[0].ToObject()!).Length
                + (!state.HasString || values.Length == 1 ? 0 : ((string?)values[1].ToObject())?.Length ?? 0);
            SqlBuiltinScalarFunction.CheckLength(state.StringLength + characters);
            if (skip?.Invoke("aggregate-string", metrics) != true)
            { metrics.ReservePlainSelectMemory(2L * characters, budget); reserved += 2L * characters; }
            state.StringLength += characters; state.HasString = true;
        }

        return credit;

        // Fixed-width values stay inline in the value ABI; size only retained references.
        static long PayloadBytes(SqlValue value, out long raw)
        {
            raw = value.Type is DatabaseType.String or DatabaseType.Binary or DatabaseType.Character or DatabaseType.JsonBinary
                ? SqlHashJoinTable.ValueBytes(value.ToObject()) : 0;
            return Math.Max(0, raw - 32L);
        }
    }

    private void AddPlainAggregateValues(GroupAggregateState state, SqlGroupAggregate aggregate, Collation collation,
        object?[] row, CancellationToken cancellationToken, DateTimeOffset timestamp, ref long reserved,
        ref SqlSelectMemory[]? aggregateMemory, IReadOnlyList<SqlGroupAggregate>? aggregates, int aggregateIndex)
    {
        var values = new SqlValue[aggregate.Arguments.Length];
        for (int i = 0; i < values.Length; i++) { values[i] = SqlValue.FromObject(row[i]); }
        long credit = AdmitNativeAggregateState(state, aggregate, collation, values, cancellationToken, ref reserved,
            ChargesAdditionalSelectBuffers ? _metrics : null, _definitions.StatementMemoryBudget, ref aggregateMemory, aggregates, aggregateIndex,
            _isDml ? SkipDmlSourceReservation : null);
        state.Accumulator.AddResolved(new SqlArguments(values, aggregate.Database, collation, cancellationToken, timestamp));
        if (credit != 0) { _metrics!.ReleasePlainSelectMemory(credit); reserved -= credit; }
    }

    private static int CompareAggregateInputs(object?[] left, object?[] right, SqlGroupAggregate aggregate, SqlExpressionEvaluator evaluator,
        CancellationToken cancellationToken)
    {
        for (int i = 0; i < aggregate.OrderBy.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = aggregate.OrderBy[i];
            int comparison = CompareOrderingValues(left[aggregate.Arguments.Length + i], right[aggregate.Arguments.Length + i],
                key.IsDescending ? -1 : 1, key.NullsFirst ? -1 : 1, key.Collation.Resolve(evaluator.SubqueryValues));
            if (comparison != 0) { return comparison; }
        }
        return 0;
    }

    private static void AddAggregateValues(SqlAggregateAccumulator accumulator, SqlGroupAggregate aggregate,
        Collation collation, object?[] row, CancellationToken cancellationToken, DateTimeOffset transactionTimestamp)
    {
        var values = new SqlValue[aggregate.Arguments.Length];
        for (int i = 0; i < values.Length; i++) { values[i] = SqlValue.FromObject(row[i]); }
        accumulator.AddResolved(new SqlArguments(values, aggregate.Database, collation, cancellationToken, transactionTimestamp));
    }

    /// <summary>
    /// Adds one input row to one group's accumulator of one aggregate call, the same way for every
    /// aggregate, a built-in's or an application's: its arguments evaluated over the row, once,
    /// converted to the value ABI on the stack and to their parameters' types. A strict aggregate's
    /// accumulator skips the row when an argument is NULL; <c>COUNT(*)</c> has no argument, so it
    /// counts every row.
    /// </summary>
    /// <remarks>
    /// The frame holds no value of the ABI: each shape adds through a frame of its own (one
    /// argument, the shape of every standard-library aggregate but <c>COUNT(*)</c>, through the
    /// accumulator's internal <c>AddResolved</c>, which converts it and makes the coded call; none;
    /// more), so the prologue of the call every row makes per aggregate clears no buffer of four
    /// values, and it is inlined into the row loop, which then holds only references for it.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRow(SqlAggregateAccumulator state, SqlGroupAggregate aggregate, Collation collation,
        SqlExpressionEvaluator evaluator, object?[] row, CancellationToken cancellationToken, DateTimeOffset transactionTimestamp)
    {
        var arguments = aggregate.Arguments;
        switch (arguments.Length)
        {
            case 1:
                // A strict aggregate's NULL row is skipped before anything is converted.
                object? argument = evaluator.Evaluate(arguments[0], row);
                if (argument is not null || aggregate.Function.NullBehavior != SqlNullBehavior.ReturnsNullOnNullInput)
                {
                    // Converted, added and coded in one frame of the accumulator's; not evaluated again.
                    state.AddResolved(argument, aggregate.FirstTarget, aggregate.Database, collation, cancellationToken, transactionTimestamp);
                }

                return;
            case 0:
                // COUNT(*): no argument, so no NULL for the strict rule to skip.
                state.AddResolved(aggregate.Database, collation, cancellationToken, transactionTimestamp);
                return;
            case <= SqlValueBuffer.Length:
                AddRowBuffered(state, aggregate, collation, evaluator, row, cancellationToken, transactionTimestamp);
                return;
            default:
                AddRowPooled(state, aggregate, collation, evaluator, row, cancellationToken, transactionTimestamp);
                return;
        }
    }

    /// <summary>Adds a row of a call of two to four arguments, converted into an inline buffer.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddRowBuffered(SqlAggregateAccumulator state, SqlGroupAggregate aggregate, Collation collation,
        SqlExpressionEvaluator evaluator, object?[] row, CancellationToken cancellationToken, DateTimeOffset transactionTimestamp)
    {
        SqlValueBuffer buffer = default;
        Span<SqlValue> values = buffer[..aggregate.Arguments.Length];
        EvaluateArguments(aggregate, evaluator, row, values);
        state.AddResolved(new SqlArguments(values, aggregate.Database, collation, cancellationToken, transactionTimestamp));
    }

    private static void AddRowPooled(SqlAggregateAccumulator state, SqlGroupAggregate aggregate, Collation collation,
        SqlExpressionEvaluator evaluator, object?[] row, CancellationToken cancellationToken, DateTimeOffset transactionTimestamp)
    {
        SqlValue[] rented = ArrayPool<SqlValue>.Shared.Rent(aggregate.Arguments.Length);
        try
        {
            Span<SqlValue> values = rented.AsSpan(0, aggregate.Arguments.Length);
            EvaluateArguments(aggregate, evaluator, row, values);
            state.AddResolved(new SqlArguments(values, aggregate.Database, collation, cancellationToken, transactionTimestamp));
        }
        finally
        {
            ArrayPool<SqlValue>.Shared.Return(rented, clearArray: true);
        }
    }

    private static void EvaluateArguments(SqlGroupAggregate aggregate, SqlExpressionEvaluator evaluator, object?[] row, Span<SqlValue> values)
    {
        var arguments = aggregate.Arguments;
        var targets = aggregate.Targets;
        for (int i = 0; i < values.Length; i++)
        {
            ref var value = ref values[i];
            value = SqlValue.FromArgument(evaluator.Evaluate(arguments[i], row), aggregate.Function, i);
            if (targets is not null && targets[i] != DatabaseType.Null
                && (targets[i] != value.Type || targets[i] == DatabaseType.Character))
            {
                value = Coerce(aggregate, i, value, targets[i]);
            }
        }
    }

    /// <summary>Converts one argument to its parameter's type, coding an integer that does not fit as the evaluator codes one.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SqlValue Coerce(SqlGroupAggregate aggregate, int index, in SqlValue value, DatabaseType target)
    {
        try
        {
            return SqlFunctionResolver.Coerce(value, target, aggregate.Function, index);
        }
        catch (ArithmeticException exception)
        {
            throw SqlEvaluationException.FromArithmetic(exception);
        }
    }

    /// <summary>Uses SQL comparison equality, with NULL keys in one group and binary values by content.</summary>
    [global::System.Diagnostics.DebuggerDisplay("GroupKeyComparer")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.GroupKeyComparer.DebugView))]
    private sealed class GroupKeyComparer : IEqualityComparer<object?[]>
    {
        private readonly IReadOnlyList<Collation> _collations;
        private readonly SqlStatementMetrics? _constraintMetrics;

        /// <summary>Initializes a new instance of the <see cref="GroupKeyComparer"/> class.</summary>
        /// <param name="collations">The collation for each group key position.</param>
        /// <param name="constraintMetrics">Statement metrics for constraint keys; null for query grouping.</param>
        public GroupKeyComparer(IReadOnlyList<Collation> collations, SqlStatementMetrics? constraintMetrics = null)
        {
            _collations = collations;
            _constraintMetrics = constraintMetrics;
        }

        public bool Equals(object?[]? left, object?[]? right)
        {
            if (left is null || right is null || left.Length != right.Length)
            {
                return false;
            }
            for (int i = 0; i < left.Length; i++)
            {
                if (_constraintMetrics is not null) { _constraintMetrics.ConstraintKeyComparisons++; }
                if (!EqualCell(left[i], right[i], _collations[i]))
                {
                    return false;
                }
            }
            return true;
        }

        internal static bool EqualCell(object? left, object? right, Collation collation)
            => left is null ? right is null : right is not null && SqlValueComparer.Compare(left, right, collation) == 0;

        public int GetHashCode(object?[] values)
        {
            var hash = new HashCode();
            for (int i = 0; i < values.Length; i++)
            {
                hash.Add(SqlValueComparer.GetHashCode(values[i], _collations[i]));
            }
            return hash.ToHashCode();
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.GroupKeyComparer value)
            {
                _ = value;
            }
        }
    }

    /// <summary>
    /// Converts a numeric value to the declared output type and reports overflow
    /// if the value falls outside that type's range.
    /// </summary>
    private static object? NormalizeGroupValue(object? value, DatabaseType type)
    {
        // A value already of the output type is returned as it is: converting it to its own type
        // yields the same value and would only box it again.
        if (type switch
        {
            DatabaseType.Int8 => value is sbyte,
            DatabaseType.Int16 => value is short,
            DatabaseType.Int32 => value is int,
            DatabaseType.Int64 => value is long,
            DatabaseType.Float32 => value is float,
            DatabaseType.Float64 => value is double,
            DatabaseType.Decimal => value is decimal,
            _ => true,
        })
        {
            return value;
        }

        // With only NULL element arguments the application has no runtime type
        // to check. Never let Convert parse text under a numeric column header.
        if (value is not (sbyte or short or int or long or float or double or decimal))
        {
            return value is null ? null : throw SqlEvaluationException.CannotCast(
                SqlType.NameOf(SqlValue.FromObject(value).Type), SqlType.ForStorage(new DatabaseTypeInfo(type)));
        }

        try
        {
            return type switch
            {
                DatabaseType.Int8 => Convert.ToSByte(value, CultureInfo.InvariantCulture),
                DatabaseType.Int16 => Convert.ToInt16(value, CultureInfo.InvariantCulture),
                DatabaseType.Int32 => Convert.ToInt32(value, CultureInfo.InvariantCulture),
                DatabaseType.Int64 => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                DatabaseType.Float32 => Convert.ToSingle(value, CultureInfo.InvariantCulture),
                DatabaseType.Float64 => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                DatabaseType.Decimal => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                _ => value,
            };
        }
        catch (OverflowException exception)
        {
            throw SqlEvaluationException.NumericValueOutOfRange(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.NormalizeGroupValueSqlEvaluation, Convert.ToString(value, CultureInfo.InvariantCulture), type), exception);
        }
    }
}
