using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Stands for a value that COUNT finds without reading it.
    private static readonly object _countedValue = true;

    // The arguments of one input row, in boxes and buffers the aggregate may keep.
    private static object?[] CopyArguments(SqlValue[] values)
    {
        var tuple = new object?[values.Length];
        for (int i = 0; i < tuple.Length; i++) { tuple[i] = SqlBinaryValue.CopyShared(values[i].ToObject()); }
        return tuple;
    }

    private static bool HasNull(SqlValue[] values)
    {
        foreach (var value in values)
        {
            if (value.IsNull) { return true; }
        }
        return false;
    }

    private static SqlProjection[] GroupOutput(SqlGroupPlan plan, int start)
    {
        // Correlated ordering reads slots already evaluated in the group.
        return plan.Projections.MapToArray((projection, i) => projection with
        {
            Value = new SqlBoundSlot(start + i),
            ColumnOrdinal = null,
        });
    }

    private Task<DatabaseResult> ExecuteGroupAsync(SqlGroupPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken) => ExecuteGroupAsync(plan, statement, cancellationToken, plan);

    private Task<DatabaseResult> ExecuteGroupAsync(SqlGroupPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlGroupPlan retentionPlan, SqlDatabaseSession? spillOwner = null)
    {
        if (spillOwner is not null && plan.Aggregates.Exists(aggregate => aggregate.OrderBy.Count > 0))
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
    {
        if (plan.Input is SqlSelectPlan scan && Strategy(scan.Access) is { } strategy &&
            CanStreamOrderedGroup(plan) && OpenOrderedScan(scan, statement, cancellationToken) is { } rows)
        { return ExecuteOrderedGroupAsync(plan, strategy, rows, null, statement, cancellationToken, spillOwner); }
        if (plan.Input is SqlJoinPlan join && DriverStrategy(join) is not null && CanStreamOrderedGroup(plan))
        { return ExecuteOrderedJoinAsync(join, plan, statement, cancellationToken, spillOwner); }
        return CanPipelineGroupInput(retentionPlan ?? plan)
            ? ExecutePipelinedGroupAsync(plan, statement, cancellationToken, spillOwner)
            : ExecuteMaterializedPlainGroupAsync(plan, statement, cancellationToken, spillOwner);
    }

    // Collection states use the statement grant for the lifetime of one group.
    // Check deferred queries again in the execution frame before opening the driver.
    private bool CanStreamOrderedGroup(SqlGroupPlan plan)
    {
        return CanPipelineSelectRetention(plan.Input, setsAside: true) && InspectGroupInput(plan, ordered: true);
    }

    // The staged body remains the reference path for DML, recursion and differential tests.
    private async Task<DatabaseResult> ExecuteMaterializedPlainGroupAsync(SqlGroupPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlDatabaseSession? spillOwner = null)
    {
        long retainedBytes = 0, inputBytes = 0;
        HashSpill? hashSpill = null;
        Exception? hashFailure = null;
        HashGroupInput? hashInput = null;
        DatabaseResultSet? input = null;
        SqlCollectedInput? collectedInput = null;
        SqlSelectMemory keyBytes = default, matchBytes = default;
        SqlSelectMemory[]? aggregateMemory = null;
        try
        {
            // Groups go to files with their input. States that must stay in memory leave the
            // file to the input alone.
            var fileOwner = RecursiveState is null && spillOwner?.Database.Engine.TempSpace is not null && IsPlainRetentionInput(plan.Input)
                && CanPipelineSelectRetention() ? spillOwner : null;
            bool canSpillGroups = fileOwner is not null && CanSpillHashGroup(plan, fileOwner);
            input = (DatabaseResultSet)await (RecursiveState is not null ? RecursiveGroupInputAsync(plan, statement, cancellationToken)
                : fileOwner is null ? ExecuteAsync(plan.Input, statement, cancellationToken)
                : canSpillGroups ? ExecuteSpillRootAsync(plan.Input, statement, cancellationToken, fileOwner, null, plan)
                : ExecuteCollectedInputAsync(plan.Input, statement, cancellationToken, fileOwner)).ConfigureAwait(false);
            hashInput = input as HashGroupInput;
            _definitions.ObserveSelectRetention?.Invoke("group-input", false,
                input is SqlMaterializedResultSet retainedInput ? retainedInput.Rows.Count : 0);
            inputBytes = AdmitSelectResult(input, cancellationToken);
            if (input is SqlSpilledResultSet spilledInput)
            { inputBytes = spilledInput.ReserveReader(statement.Metrics, _definitions.StatementMemoryBudget, converting: true); }
            if (input is SqlMaterializedResultSet large && inputBytes > _definitions.StatementMemoryBudget / 4)
            {
                collectedInput = new SqlCollectedInput(large, ref inputBytes, _metrics!, _definitions.StatementMemoryBudget,
                    canSpillGroups ? null : fileOwner, cancellationToken);
            }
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
            var groups = new Dictionary<object?[], GroupAggregateSlot[]>(new GroupKeyComparer(keyCollations));
            if (keys.Count == 0)
            {
                // The implicit global group exists even on empty input.
                groups.Add([], CreateStates());
            }
            bool observedAdmission = false;
            await foreach (var source in (collectedInput?.GetRowsAsync(cancellationToken) ?? input.GetRowsAsync(cancellationToken)).ConfigureAwait(false))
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
                            RetainSelectRow(ref keyBytes, key);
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
                    if (states[i].Buffer is not { } state)
                    {
                        AddPlainGroupRow(states[i].Accumulator, aggregates[i], aggregateCollations[i], evaluator, row, cancellationToken, statement.TransactionStart, ref retainedBytes, ref aggregateMemory, aggregates, i);
                    }
                    else
                    {
                        if (ChargesSelectBuffers) { aggregateMemory ??= new SqlSelectMemory[3 * aggregates.Count]; }
                        AddAggregateInput(state, aggregates[i], aggregateCollations[i], evaluator, row, cancellationToken,
                            statement.TransactionStart, RecursiveScratch, RecursiveScratch is not null, ref retainedBytes, ChargesSelectBuffers ? _metrics : null,
                            _definitions.StatementMemoryBudget, aggregateMemory, i, _isDml ? SkipDmlSourceReservation : null);
                    }
                }
            }

            collectedInput?.Dispose();
            ReleaseGroupInput(input, ref inputBytes);
            if (input is HashGroupInput stagedInput) { stagedInput.Consumed(); }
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
            var sequenceOrdering = !plan.IsDistinct && plan.OrderBy is not SqlDistinctOnOrdering &&
                DeferProjection(plan.Projections, plan.OrderBy.Count != 0 ? plan.Limit : null)
                ? OrderingOutputSlots(plan.OrderBy, projectionStart) : null;
            bool deferredSequence = sequenceOrdering is not null && plan.OrderBy.Count > 0 && !OrderingUsesSequence(plan.Projections, sequenceOrdering);
            bool correlatedOrdering = _subqueryValues is { HasCorrelatedQueries: true } && plan.OrderBy.Count > 0;
            using var collected = new SqlRowCollector(plan.OrderBy, _subqueryValues,
                plan.IsDistinct ? null : plan.Limit, plan.IsDistinct ? null : plan.Offset,
                cancellationToken, statement.Metrics, SelectBufferBudget, output: SqlWindowMemory.TakeOutput(_metrics, plan.Projections), catalog: _catalog);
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
                    if (states[i].Buffer is { Inputs: not null } state)
                    {
                        var ordered = SortRows(state.Inputs, state.Ordering, evaluator, cancellationToken);
                        long orderedBytes = AdmitSelectRows(ordered, cancellationToken);
                        try
                        {
                            foreach (var values in ordered)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                AddPlainAggregateValues(state.Accumulator, aggregates[i], aggregateCollations[i], values, cancellationToken, statement.TransactionStart, ref retainedBytes, ref aggregateMemory, aggregates, i);
                            }
                        }
                        finally { ReleaseSelectMemory(ref orderedBytes); }
                    }
                    row[key.Length + i] = aggregates[i].Finish(states[i].Accumulator, cancellationToken);
                }
                await PrepareSubqueriesAsync(plan.Having, row, statement, cancellationToken).ConfigureAwait(false);
                if (!evaluator.Matches(plan.Having, row))
                {
                    continue;
                }
                if (deferredSequence) { var retained = row[..projectionStart]; RecursiveScratch?.Retain(retained); RetainSelectRow(ref matchBytes, retained); matches.Add(retained); continue; }
                for (int i = 0; i < plan.Projections.Count; i++)
                {
                    await PrepareSubqueriesAsync(plan.Projections[i].Value, row, statement, cancellationToken).ConfigureAwait(false);
                    row[projectionStart + i] = NormalizeGroupValue(
                        evaluator.Evaluate(plan.Projections[i].Value!, row, copySharedBinary: true), plan.Projections[i].Type);
                }
                if (sequenceOrdering is not null && collected.SkipSequenceOffset()) { continue; }
                if (correlatedOrdering) { RecursiveScratch?.Retain(row); RetainSelectRow(ref matchBytes, row); matches.Add(row); }
                else
                {
                    if (plan.IsDistinct)
                    {
                        projectionCollations = CaptureProjectionCollations(plan.Projections, evaluator, projectionCollations, cancellationToken);
                    }
                    var orderingKeys = collected.Keys();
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
                var output = GroupOutput(plan, projectionStart);
                return await MaterializeCorrelatedSelectAsync(matches, output, plan.OrderBy, plan.Limit, plan.Offset,
                    plan.IsDistinct, evaluator, statement, cancellationToken).ConfigureAwait(false);
            }
            if (collected.HasSpilled)
            {
                groups.Clear(); groups.TrimExcess();
                ReleaseSelectMemory(ref keyBytes); ReleaseGroupMemory(aggregateMemory, ref retainedBytes); aggregateMemory = null;
            }
            return FinishCollected(collected, plan.Projections, plan.Limit, plan.Offset,
                plan.IsDistinct, evaluator, cancellationToken, projectionCollations, spillOwner: spillOwner);

            // One accumulator per group, per aggregate call, per statement, owned here and never shared.
            GroupAggregateSlot[] CreateStates()
            {
                RecursiveScratch?.Reserve(GroupStateBytes(aggregates, recursive: true));
                if (ChargesSelectBuffers) { ReserveSelectMemory(ref retainedBytes, GroupStateBytes(aggregates)); }
                return CreateGroupStates(aggregates, aggregateCollations, _subqueryValues, cancellationToken, statement.TransactionStart);
            }
        }
        catch (Exception failure) { hashFailure = failure; if (hashInput is not null) { hashInput.Failure = failure; } throw; }
        finally
        {
            try
            {
                collectedInput?.Dispose(hashFailure);
                if (input is not null) { await input.DisposeAsync().ConfigureAwait(false); }
            }
            finally
            {
                ReleaseSelectMemory(ref inputBytes); ReleaseSelectMemory(ref keyBytes); ReleaseSelectMemory(ref matchBytes); ReleaseGroupMemory(aggregateMemory, ref retainedBytes);
                hashSpill?.Dispose(hashFailure);
            }
        }
    }

    // Every row is read. The groups have counted what they keep of it.
    private void ReleaseGroupInput(DatabaseResultSet input, ref long inputBytes)
    {
        if (input is SqlMaterializedResultSet collected)
        {
            if (RecursiveScratch is { } memory)
            {
                foreach (var row in collected.Rows) { memory.ReleaseRow(row); }
                memory.Release(collected.RowBufferBytes);
            }
            collected.ClearRows();
        }
        ReleaseSelectMemory(ref inputBytes);
    }

    // The states of such a group stay in memory, but the rows it collects first can wait in a
    // file. They are no result of the session.
    private async Task<DatabaseResult> ExecuteCollectedInputAsync(SqlPlan input, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlDatabaseSession spillOwner)
    {
        statement.Metrics.BeginInternalResult();
        try { return await ExecuteSpillRootAsync(input, statement, cancellationToken, spillOwner, null).ConfigureAwait(false); }
        finally { statement.Metrics.EndInternalResult(); }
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
            using var stored = plan.Input is SqlSelectPlan scan
                ? OpenGroupInput(scan, plan, statement, cancellationToken) : null;
            await using var inputRows = stored is null
                ? EnumerateGroupInputAsync(plan, statement, cancellationToken, spillOwner).GetAsyncEnumerator(cancellationToken) : null;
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
                var groups = new Dictionary<object?[], GroupAggregateSlot[]>(new GroupKeyComparer(keyCollations));
                GroupAggregateSlot[]? global = null;
                if (keys.Count == 0)
                {
                    // The implicit global group exists even on empty input.
                    global = CreateStates();
                    groups.Add([], global);
                }
                // A plain COUNT(*) can consume the confirmed version prefix in the
                // storage filter. No value, expression or row escapes this reader.
                if (global is [{ Buffer: null }] && aggregates is
                    [{ Function: SqlCountFunction, Arguments.Length: 0, Filter: null }] &&
                    plan.Input is SqlSelectPlan { Source.Reads.Count: 0, Where: null } count &&
                    count.Access.GetType() == typeof(SqlScanPath) && !ForceHeapForCoveredReads)
                {
                    drainInput = false;
                    CountStoredRows(count, global[0].Accumulator, statement, cancellationToken);
                }
                while (drainInput && (stored is StoredScan { Aggregating: true } reader
                    ? reader.MoveToMiss(global, ref retainedBytes, ref aggregateMemory)
                    : stored?.MoveNext() ?? await inputRows!.MoveNextAsync().ConfigureAwait(false)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var direct = stored as StoredScan;
                    if (direct is not { Aggregating: true }) { direct = null; }
                    var states = global;
                    var row = direct is null ? stored?.Current ?? inputRows!.Current : null;
                    var key = direct?.ReadKey() ?? (keys.Count == 0 ? [] : new object?[keys.Count]);
                    if (direct is null)
                    {
                        for (int i = 0; i < key.Length; i++)
                        {
                            key[i] = evaluator.Evaluate(keys[i].Value, row!);
                        }
                    }
                    if (states is null && !groups.TryGetValue(key, out states))
                    {
                        if (hashSpill is null)
                        {
                            long previousBytes = keyBytes.Bytes;
                            try
                            {
                                RecursiveScratch?.Retain(key);
                                RetainSelectRow(ref keyBytes, key);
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
                            await AppendHashGroupInputAsync(hashSpill!, key, row ?? direct!.Current, hashSpill!.NextOrdinal(), plan, evaluator, statement, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                    }
                    if (direct is not null)
                    {
                        direct.Accumulate(states, ref retainedBytes, ref aggregateMemory);
                        continue;
                    }
                    for (int i = 0; i < states.Length; i++)
                    {
                        // CanPipelineSelectRetention excludes correlated queries. The
                        // remaining subqueries have already supplied their slots.
                        var aggregate = aggregates[i];
                        if (aggregate.Filter is not null && !evaluator.Matches(aggregate.Filter, row!)) { continue; }
                        if (states[i].Buffer is not { } state)
                        {
                            AddPlainGroupRow(states[i].Accumulator, aggregate, aggregateCollations[i], evaluator, row!, cancellationToken, statement.TransactionStart, ref retainedBytes, ref aggregateMemory, aggregates, i);
                        }
                        else
                        {
                            if (ChargesSelectBuffers) { aggregateMemory ??= new SqlSelectMemory[3 * aggregates.Count]; }
                            AddAggregateInput(state, aggregate, aggregateCollations[i], evaluator, row!, cancellationToken,
                            statement.TransactionStart, RecursiveScratch, RecursiveScratch is not null, ref retainedBytes, ChargesSelectBuffers ? _metrics : null, _definitions.StatementMemoryBudget, aggregateMemory, i);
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
                var sequenceOrdering = !plan.IsDistinct && plan.OrderBy is not SqlDistinctOnOrdering &&
                    DeferProjection(plan.Projections, plan.OrderBy.Count != 0 ? plan.Limit : null)
                    ? OrderingOutputSlots(plan.OrderBy, projectionStart) : null;
                bool deferredSequence = sequenceOrdering is not null && plan.OrderBy.Count > 0 && !OrderingUsesSequence(plan.Projections, sequenceOrdering);
                bool correlatedOrdering = _subqueryValues is { HasCorrelatedQueries: true } && plan.OrderBy.Count > 0;
                using var collected = new SqlRowCollector(plan.OrderBy, _subqueryValues,
                    plan.IsDistinct ? null : plan.Limit, plan.IsDistinct ? null : plan.Offset,
                    cancellationToken, statement.Metrics, SelectBufferBudget, output: SqlWindowMemory.TakeOutput(_metrics, plan.Projections), catalog: _catalog);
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
                        if (states[i].Buffer is { Inputs: not null } state)
                        {
                            var ordered = SortRows(state.Inputs, state.Ordering, evaluator, cancellationToken);
                            long orderedBytes = AdmitSelectRows(ordered, cancellationToken);
                            try
                            {
                                foreach (var values in ordered)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    AddPlainAggregateValues(state.Accumulator, aggregates[i], aggregateCollations[i], values, cancellationToken, statement.TransactionStart, ref retainedBytes, ref aggregateMemory, aggregates, i);
                                }
                            }
                            finally { ReleaseSelectMemory(ref orderedBytes); }
                        }
                        row[key.Length + i] = aggregates[i].Finish(states[i].Accumulator, cancellationToken);
                    }
                    await PrepareSubqueriesAsync(plan.Having, row, statement, cancellationToken).ConfigureAwait(false);
                    if (!evaluator.Matches(plan.Having, row))
                    {
                        continue;
                    }
                    if (deferredSequence) { var retained = row[..projectionStart]; RecursiveScratch?.Retain(retained); RetainSelectRow(ref matchBytes, retained); matches.Add(retained); continue; }
                    for (int i = 0; i < plan.Projections.Count; i++)
                    {
                        await PrepareSubqueriesAsync(plan.Projections[i].Value, row, statement, cancellationToken).ConfigureAwait(false);
                        row[projectionStart + i] = NormalizeGroupValue(
                            evaluator.Evaluate(plan.Projections[i].Value!, row, copySharedBinary: true), plan.Projections[i].Type);
                    }
                    if (sequenceOrdering is not null && collected.SkipSequenceOffset()) { continue; }
                    if (correlatedOrdering) { RecursiveScratch?.Retain(row); RetainSelectRow(ref matchBytes, row); matches.Add(row); }
                    else
                    {
                        if (plan.IsDistinct)
                        {
                            projectionCollations = CaptureProjectionCollations(plan.Projections, evaluator, projectionCollations, cancellationToken);
                        }
                        var orderingKeys = collected.Keys();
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
                    var output = GroupOutput(plan, projectionStart);
                    return await MaterializeCorrelatedSelectAsync(matches, output, plan.OrderBy, plan.Limit, plan.Offset,
                        plan.IsDistinct, evaluator, statement, cancellationToken).ConfigureAwait(false);
                }
                if (collected.HasSpilled)
                {
                    groups.Clear(); groups.TrimExcess();
                    ReleaseSelectMemory(ref keyBytes); ReleaseGroupMemory(aggregateMemory, ref retainedBytes); aggregateMemory = null;
                }
                return FinishCollected(collected, plan.Projections, plan.Limit, plan.Offset,
                    plan.IsDistinct, evaluator, cancellationToken, projectionCollations, spillOwner: spillOwner);

                // One accumulator per group, per aggregate call, per statement, owned here and never shared.
                GroupAggregateSlot[] CreateStates()
                {
                    RecursiveScratch?.Reserve(GroupStateBytes(aggregates, recursive: true));
                    if (ChargesSelectBuffers) { ReserveSelectMemory(ref retainedBytes, GroupStateBytes(aggregates)); }
                    return CreateGroupStates(aggregates, aggregateCollations, _subqueryValues, cancellationToken, statement.TransactionStart);
                }
            }
            catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
            { drainInput = false; throw; }
            finally
            {
                // Base completed this input before any key/transition could fail. Preserve its
                // predicate calls and visits on consumer failure; cancellation still disposes it.
                if (drainInput)
                {
                    // A consumer failure still checks later matching rows for damage.
                    while (stored?.MoveNext() ?? await inputRows!.MoveNextAsync().ConfigureAwait(false))
                    { if (stored is StoredScan scanToDrain) { _ = scanToDrain.Current; } }
                }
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

    // The key, the replay entry and the data retained by each call are separate reservations.
    // Grouping sets buffer all calls. Recursive scratch accounts for its input buffers separately.
    internal static long GroupStateBytes(IReadOnlyList<SqlGroupAggregate> aggregates, bool groupingSets = false, bool recursive = false)
    {
        long bytes = 128L + 128L * aggregates.Count;
        if (recursive) { return bytes; }
        for (int i = 0; i < aggregates.Count; i++)
        {
            var aggregate = aggregates[i];
            if (groupingSets || aggregate.IsBuffered)
            {
                bytes += 192L + 128L * aggregate.OrderBy.Count + 32L * aggregate.ArgumentCollations.Count;
            }
        }
        return bytes;
    }

    internal static GroupAggregateSlot[] CreateGroupStates(IReadOnlyList<SqlGroupAggregate> aggregates, Collation[] collations,
        SqlSubqueryValues? subqueries, CancellationToken token, DateTimeOffset timestamp, bool[]? adjacent = null,
        GroupAggregateSlot[]? reusable = null)
    {
        var states = reusable ?? new GroupAggregateSlot[aggregates.Count];
        for (int i = 0; i < states.Length; i++)
        {
            var aggregate = aggregates[i];
            var accumulator = aggregate.Function.CreateAccumulator(new SqlFunctionContext(aggregate.Database, collations[i], token, timestamp));
            states[i] = new GroupAggregateSlot(accumulator, aggregate, subqueries, adjacent?[i] == true);
        }
        return states;
    }

    // One reference per call. FILTER needs no storage in the group.
    [System.Diagnostics.DebuggerDisplay("Group aggregate")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(GroupAggregateSlot.DebugView))]
    internal readonly struct GroupAggregateSlot
    {
        private readonly object _state;

        internal GroupAggregateSlot(SqlAggregateAccumulator accumulator, SqlGroupAggregate aggregate, SqlSubqueryValues? subqueries, bool adjacent = false)
        {
            _state = aggregate.IsBuffered && (!adjacent || aggregate.InputOrdering.Count != 0)
                ? new GroupAggregateState(accumulator, aggregate, subqueries, adjacent) : accumulator;
        }

        internal GroupAggregateState? Buffer => _state as GroupAggregateState;
        internal SqlAggregateAccumulator Accumulator => _state as SqlAggregateAccumulator ?? ((GroupAggregateState)_state).Accumulator;

        private sealed class DebugView
        {
            public DebugView(GroupAggregateSlot value) { _ = value; }
        }
    }

    // DISTINCT belongs to the executor so an application's accumulator sees the same
    // coerced SQL equivalence classes as built-ins. Ordered calls retain only distinct
    // tuples when requested, choosing their first representative in stable sorted order.
    [global::System.Diagnostics.DebuggerDisplay("GroupAggregateState")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.GroupAggregateState.DebugView))]
    internal class GroupAggregateState
    {
        internal readonly SqlAggregateAccumulator Accumulator;
        internal readonly Dictionary<object?[], object?[]>? Distinct;
        internal readonly List<object?[]>? Inputs;
        internal readonly IReadOnlyList<SqlBoundOrdering> Ordering;
        internal long StringLength;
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

        internal GroupAggregateState(SqlAggregateAccumulator accumulator, SqlGroupAggregate aggregate, SqlSubqueryValues? subqueries, bool adjacent = false)
        {
            Accumulator = accumulator;
            if (!adjacent && aggregate.Call.Quantifier == Language.SqlSetQuantifier.Distinct)
            {
                var collations = new Collation[aggregate.ArgumentCollations.Count];
                for (int i = 0; i < collations.Length; i++) { collations[i] = aggregate.ArgumentCollations[i].Resolve(subqueries); }
                Distinct = new(new GroupKeyComparer(collations));
            }
            Ordering = aggregate.InputOrdering;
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
        var tuple = CopyArguments(values);
        // Without ordering keys the tuple is its own representative. Only an
        // explicit ordering can replace the representative of an equal tuple.
        var row = tuple;
        if (aggregate.OrderBy.Count != 0)
        {
            row = new object?[tuple.Length + aggregate.OrderBy.Count];
            tuple.CopyTo(row, 0);
        }
        for (int i = 0; i < aggregate.OrderBy.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            row[tuple.Length + i] = evaluator.Evaluate(aggregate.OrderBy[i].Key, source, copySharedBinary: true);
        }
        // Keys are input expressions even for rows the transition function skips.
        if (aggregate.Function.NullBehavior == SqlNullBehavior.ReturnsNullOnNullInput && HasNull(values) ||
            aggregate.Function is SqlStringAggregateFunction && values[0].IsNull) { return 0; }
        if (aggregate.Call.Quantifier == Language.SqlSetQuantifier.Distinct)
        {
            bool chargeDistinct = state.Distinct is not null && metrics is not null &&
                skip?.Invoke("aggregate-distinct", metrics) != true;
            // With adjacent arguments the last ordered input is the only possible
            // duplicate. Its representative can still change under the call's ORDER BY.
            object?[]? previous = null;
            if (state.Distinct is not null) { state.Distinct.TryGetValue(tuple, out previous); }
            else if (state.Inputs is { Count: > 0 } inputs && GroupKeyComparer.EqualCell(
                inputs[^1][0], tuple[0], aggregate.ArgumentCollations[0].Resolve(evaluator.SubqueryValues)))
            { previous = inputs[^1]; }
            if (previous is not null)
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
                        if (chargeDistinct && (distinctWide || aggregateMemory![3 * aggregateIndex].HasWideCells))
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
            state.Distinct?.Add(tuple, row);
        }
        if (state.Inputs is null)
        {
            long credit = AdmitNativeAggregateState(state.Accumulator, values, ref reserved, metrics, budget, ref aggregateMemory, null, aggregateIndex, skip);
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

    private void AddPlainGroupRow(SqlAggregateAccumulator accumulator, SqlGroupAggregate aggregate, Collation collation,
        SqlExpressionEvaluator evaluator, object?[] row, CancellationToken cancellationToken, DateTimeOffset timestamp, ref long reserved,
        ref SqlSelectMemory[]? aggregateMemory, IReadOnlyList<SqlGroupAggregate>? aggregates, int aggregateIndex)
    {
        if (!ChargesSelectBuffers || aggregate.Function is not (SqlExtremumFunction or SqlStringAggregateFunction))
        { AddRow(accumulator, aggregate, collation, evaluator, row, cancellationToken, timestamp); return; }
        SqlValueBuffer buffer = default;
        Span<SqlValue> values = buffer[..aggregate.Arguments.Length];
        EvaluateArguments(aggregate, evaluator, row, values);
        long credit = AdmitNativeAggregateState(accumulator, values, ref reserved, _metrics, _definitions.StatementMemoryBudget,
            ref aggregateMemory, aggregates, aggregateIndex, _isDml ? SkipDmlSourceReservation : null);
        accumulator.AddResolved(new SqlArguments(values, aggregate.Database, collation, cancellationToken, timestamp));
        if (credit != 0) { _metrics!.ReleasePlainSelectMemory(credit); reserved -= credit; }
    }

    internal static long AdmitNativeAggregateState(SqlAggregateAccumulator accumulator, ReadOnlySpan<SqlValue> values, ref long reserved, SqlStatementMetrics? metrics, long budget,
        ref SqlSelectMemory[]? aggregateMemory, IReadOnlyList<SqlGroupAggregate>? aggregates, int aggregateIndex,
        Func<string, SqlStatementMetrics, bool>? skip = null)
    {
        if (metrics is null || values.IsEmpty || values[0].IsNull) { return 0; }
        long credit = 0;
        if (accumulator is SqlExtremumFunction.Accumulator extreme)
        {
            if (skip?.Invoke("aggregate-extremum", metrics) == true) { return 0; }
            var previous = extreme.Value;
            if (extreme.Replaces(values[0]))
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
            }
        }
        else if (accumulator is SqlStringAggregateFunction.Accumulator text)
        {
            long characters = text.AdditionalCharacters(new SqlArguments(values));
            if (skip?.Invoke("aggregate-string", metrics) != true)
            { metrics.ReservePlainSelectMemory(2L * characters, budget); reserved += 2L * characters; }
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

    private void AddPlainAggregateValues(SqlAggregateAccumulator accumulator, SqlGroupAggregate aggregate, Collation collation,
        object?[] row, CancellationToken cancellationToken, DateTimeOffset timestamp, ref long reserved,
        ref SqlSelectMemory[]? aggregateMemory, IReadOnlyList<SqlGroupAggregate>? aggregates, int aggregateIndex)
    {
        var values = new SqlValue[aggregate.Arguments.Length];
        for (int i = 0; i < values.Length; i++) { values[i] = SqlValue.FromObject(row[i]); }
        long credit = AdmitNativeAggregateState(accumulator, values, ref reserved,
            ChargesSelectBuffers ? _metrics : null, _definitions.StatementMemoryBudget, ref aggregateMemory, aggregates, aggregateIndex,
            _isDml ? SkipDmlSourceReservation : null);
        accumulator.AddResolved(new SqlArguments(values, aggregate.Database, collation, cancellationToken, timestamp));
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
                object? argument = IsCountedLargeValue(aggregate, row) ? _countedValue : evaluator.Evaluate(arguments[0], row);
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

    // COUNT asks only whether its argument is null, so a value stored outside the row is not read for it.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCountedLargeValue(SqlGroupAggregate aggregate, object?[] row)
        => aggregate.Function is SqlCountFunction && aggregate.Arguments is [SqlBoundColumn counted] && row[counted.Ordinal] is SqlLargeValue;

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
        // A DISTINCT aggregate compares the values that it counts.
        bool counted = aggregate.Call.Quantifier != Language.SqlSetQuantifier.Distinct && IsCountedLargeValue(aggregate, row);
        for (int i = 0; i < values.Length; i++)
        {
            ref var value = ref values[i];
            value = SqlValue.FromArgument(counted ? _countedValue : evaluator.Evaluate(arguments[i], row), aggregate.Function, i);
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
    internal sealed class GroupKeyComparer : IEqualityComparer<object?[]>
    {
        private readonly IReadOnlyList<Collation> _collations;
        internal IReadOnlyList<Collation> Collations => _collations;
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
                DatabaseType.Decimal => value switch
                {
                    float number => ApproximateNumber.ToDecimal(number),
                    double number => ApproximateNumber.ToDecimal(number),
                    _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                },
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
