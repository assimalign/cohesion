using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private static SqlMaterializedResultSet ReadSpilledInput(SqlWindowInputSpool source, SqlWindowMemory memory,
        CancellationToken token)
    {
        var rows = new List<object?[]>();
        foreach (var row in source.Read(token))
        {
            memory.Retain(row);
            rows.Add(row);
        }
        return new SqlMaterializedResultSet(source.Columns, rows);
    }

    private async Task<DatabaseResult> ExecuteWindowAggregateAsync(SqlWindowAggregatePlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlDatabaseSession? spillOwner = null)
    {
        using var memory = WindowMemory(plan, statement.Metrics, spillOwner);
        // Statement caches, joined DML and recursive scratch keep their own
        // reservations across this stage, including each spilled pass.
        memory.Reserve(WindowFixedBytes(plan));
        DatabaseResult inputResult;
        memory.ExpectOutput(((SqlRelationPlan)plan.Input).OutputProjections);
        try
        {
            inputResult = await (spillOwner is null
                ? ExecuteAsync(plan.Input, statement, cancellationToken)
                : ExecuteSpillWindowInputAsync(plan.Input, statement, cancellationToken, spillOwner)).ConfigureAwait(false);
        }
        catch (SqlExecutionException failure) when (spillOwner is not null && (SqlWindowInputSpool.IsMemoryRefusal(failure)
            || failure.Diagnostics[0].Code is StorageTempException.EngineQuotaCode or StorageTempException.StatementQuotaCode or StorageTempException.FreeSpaceCode))
        {
            if (SqlOperatorSpillRefusal.RowFailure(statement.Metrics, failure) is not null) { throw; }
            var original = memory.SpillRefusal;
            if (original is not null && !ReferenceEquals(original, failure))
            { original.Data[nameof(SqlWindowInputSpool)] = failure; ExceptionDispatchInfo.Throw(original); }
            if (!SqlWindowInputSpool.IsMemoryRefusal(failure))
            {
                var refusal = SqlExecutionException.StatementMemoryBudget(_definitions.StatementMemoryBudget);
                refusal.Data[nameof(SqlWindowInputSpool)] = failure; throw refusal;
            }
            throw;
        }
        finally { memory.CancelOutput(); }
        await using var stageInput = (DatabaseResultSet)inputResult;
        using var expressions = _subqueryValues?.BeginWindow(memory);
        var input = stageInput as SqlMaterializedResultSet;
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        var rows = new List<object?[]>();
        int width = plan.InputWidth;
        foreach (var group in plan.Groups) { width += group.Functions.Count; }
        WindowPartitionOrder sorted = WindowPartitionOrder.Empty;
        object?[][]? keys = null;
        Collation[]? collations = null;
        long keyBytes = 0;
        var frameOffsets = new Dictionary<SqlWindowFrameBinding, (object Start, object End)>();
        int copied = 0;
        bool expressionsStarted = false, outputStarted = false;
        long previousVisits = statement.Metrics.WindowFrameWorkVisits;
        if (memory is SqlWindowMemory.Positional { Active: true } positions &&
            TryPositionalWindow(plan, stageInput, positions, width, evaluator, spillOwner, frameOffsets, cancellationToken) is { } completed)
        { return completed; }
        _catalog.ObserveWindowForTest?.Invoke("rows");
        if (stageInput is SqlWindowInputSpool spooledInput)
        {
            if (memory is SqlWindowMemory.Positional { Active: true } onDisk) { onDisk.Recount(null, cancellationToken); }
            if (spillOwner is not null)
            {
                return await PreserveWindowRefusalAsync(SpillWindowStageAsync(spooledInput, plan, width, spillOwner,
                    statement, cancellationToken, memory, evaluator, rows, frameOffsets, ComputePartitionAsync,
                    FrameOffsetAsync, BindPartition), spooledInput.Refusal!, statement.Metrics).ConfigureAwait(false);
            }
            // The input can use files although its window cannot. The groups and
            // hash tables below are gone now, so more rows can fit than before.
            foreach (var offsets in frameOffsets.Values)
            { memory.Reserve(128); memory.RetainValue(offsets.Start); memory.RetainValue(offsets.End); }
            input = ReadSpilledInput(spooledInput, memory, cancellationToken);
        }
        try
        {
            if (memory is SqlWindowMemory.Positional { Active: true } retry)
            {
                retry.Recount(input!.Rows, cancellationToken);
                foreach (var offsets in frameOffsets.Values)
                { memory.Reserve(128); memory.RetainValue(offsets.Start); memory.RetainValue(offsets.End); }
            }
            long inputBufferBytes = input!.RowBufferBytes;
            memory.Reserve(inputBufferBytes); // input and growing augmented list coexist
            for (int index = 0; index < input.Rows.Count; index++)
            {
                var source = input.Rows[index];
                cancellationToken.ThrowIfCancellationRequested();
                var row = new object?[width];
                Array.Copy(source, row, source.Length);
                memory.Retain(row);
                rows.Add(row);
                input.ClearRow(index);
                memory.ReleaseRow(source);
                copied++;
            }
            input.ClearRows();
            memory.Release(inputBufferBytes);
            memory.Reserve(128L + 4L * rows.Count); // exact sort index plus fixed sort scratch
            sorted = new WindowPartitionOrder(SqlListExtensions.Ordinals(0, rows.Count));
            if (spillOwner is not null) { AdmitWindow(plan, rows.Count, memory); }
            foreach (var group in plan.Groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (statement.Metrics.Analysis(group) is { } work) { work.Candidates += rows.Count; }
                var sortWork = statement.Metrics.Analysis(group.Functions);
                if (!group.SortShared)
                {
                    if (keyBytes > 0) { ReleaseKeys(); }
                    ReserveKeys(128L + (group.Partition.Count + group.Ordering.Count) * 64L + 8L * rows.Count);
                    SqlBoundOrdering[] ordering = [.. group.Partition, .. group.Ordering];
                    keys = new object?[rows.Count][];
                    collations = new Collation[ordering.Length];
                    for (int i = 0; i < rows.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ReserveKeys(24L + 8L * ordering.Length);
                        keys[i] = new object?[ordering.Length];
                        for (int k = 0; k < ordering.Length; k++)
                        {
                            expressionsStarted = true;
                            await PrepareSubqueriesAsync(ordering[k].Key, rows[i], statement, cancellationToken).ConfigureAwait(false);
                            var value = evaluator.Evaluate(ordering[k].Key, rows[i]);
                            if (value is not null) { memory.RetainValue(value); }
                            keys[i][k] = value;
                            collations[k] = ordering[k].Collation.Resolve(_subqueryValues);
                        }
                    }
                    if (_subqueryValues is { HasCorrelatedQueries: true } keyFrame && RecursiveState is null)
                    { keyFrame.EndRow(); }
                    int comparisons = 0;
                    try
                    {
                        Array.Sort(sorted.Indexes, (a, b) =>
                        {
                            if ((comparisons++ & 63) == 0) { cancellationToken.ThrowIfCancellationRequested(); }
                            for (int k = 0; k < ordering.Length; k++)
                            {
                                int comparison = CompareWindowKey(keys[a][k], keys[b][k], ordering[k], collations[k]);
                                if (comparison != 0) { return comparison; }
                            }
                            return a.CompareTo(b);
                        });
                    }
                    catch (InvalidOperationException failure) when (failure.InnerException is DatabaseException or OperationCanceledException)
                    { ExceptionDispatchInfo.Throw(failure.InnerException); throw; }
                    if (sortWork is not null) { sortWork.Candidates++; }
                }
                else if (group.HasGroupColumn)
                {
                    // A shorter ordering no longer needs the suffix. Holding it through
                    // subsequent frames could cost more than a separate, shorter sort.
                    int keep = group.Partition.Count + group.Ordering.Count;
                    long suffix = (collations!.Length - keep) * 64L;
                    Array.Resize(ref collations, keep);
                    memory.Release(suffix); keyBytes -= suffix;
                    for (int i = 0; i < keys!.Length; i++)
                    {
                        var key = keys[i];
                        if (key.Length == keep) { break; }
                        cancellationToken.ThrowIfCancellationRequested();
                        ReserveKeys(24L + 8L * keep);
                        keys[i] = key[..keep];
                        for (int k = keep; k < key.Length; k++) { if (key[k] is { } value) { memory.ReleaseValue(value); } }
                        long bytes = 24L + 8L * key.Length;
                        memory.Release(bytes); keyBytes -= bytes;
                    }
                    if (group.OrderPeersByOrdinal)
                    {
                        // The prefix is already ordered. Restore only the input ordinals
                        // inside each peer set, without evaluating the keys again.
                        for (int start = 0, end; start < sorted.Indexes.Length; start = end)
                        {
                            end = start + 1;
                            while (end < sorted.Indexes.Length && SameKeys(start, end, keep)) { end++; }
                            if (end > start + 1) { Array.Sort(sorted.Indexes, start, end - start); }
                        }
                    }
                }
                // A group without keys evaluates its first expression here.
                expressionsStarted = true;
                for (int passIndex = 0; passIndex < group.PassCount; passIndex++)
                {
                    var pass = group.Pass(passIndex);
                    if (rows.Count > 0)
                    {
                        foreach (var function in pass.Functions)
                        {
                            if (function.Frame is { } frame && !frameOffsets.ContainsKey(frame))
                            {
                                memory.Reserve(128);
                                var offsets = (await FrameOffsetAsync(frame.StartOffset, frame.Syntax.Mode).ConfigureAwait(false), await FrameOffsetAsync(frame.EndOffset, frame.Syntax.Mode).ConfigureAwait(false));
                                memory.RetainValue(offsets.Item1); memory.RetainValue(offsets.Item2);
                                frameOffsets.Add(frame, offsets);
                            }
                        }
                    }
                    int partitionStart = 0;
                    while (partitionStart < sorted.Indexes.Length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int partitionEnd = partitionStart + 1;
                        while (partitionEnd < sorted.Indexes.Length && SameKeys(partitionStart, partitionEnd, pass.Partition.Count)) { partitionEnd++; }
                        // Partition scratch is admitted and released at the partition boundary. Output
                        // cells remain in the separately charged input/result rows until the stage ends.
                        long scratch = 768L + pass.Functions.Count * 128L;
                        memory.Reserve(scratch);
                        memory.BeginPartition();
                        try { await ComputePartitionAsync(partitionStart, partitionEnd, pass, bytes => { memory.Reserve(bytes); scratch += bytes; }).ConfigureAwait(false); }
                        finally
                        {
                            if (_subqueryValues is { HasCorrelatedQueries: true } frame) { frame.BeginRow([], RecursiveState?.Memory); }
                            memory.EndPartition();
                            memory.Release(scratch);
                        }
                        partitionStart = partitionEnd;
                    }
                }
            }
            // The final projection reads the grouped row and its window results directly.
            if (plan.Groups[^1].HasGroupColumn) { ReleaseKeys(); }
            memory.ProjectingResult = true;
            outputStarted = true;
            memory.ExpectOutput(plan.Projections);
            var result = HasCorrelatedWindowOutput(plan)
                ? await ExecuteCorrelatedSelectAsync(rows, plan.Projections, null, plan.OrderBy, plan.Limit, plan.Offset,
                    plan.IsDistinct, statement, cancellationToken).ConfigureAwait(false)
                : MaterializeSelect(rows, plan.Projections, plan.OrderBy, plan.Limit, plan.Offset, plan.IsDistinct,
                    evaluator, plan.OrderByProjections, cancellationToken,
                    spillOwner: plan.OrderBy.Count == 0 && !plan.IsDistinct ? spillOwner : null);
            TransferWindowValues(memory, statement, cancellationToken);
            return result;
        }
        catch (SqlExecutionException failure) when (memory.SpillRefusal is { } original &&
            failure.Diagnostics[0].Code is StorageTempException.EngineQuotaCode or StorageTempException.StatementQuotaCode or StorageTempException.FreeSpaceCode &&
            SqlOperatorSpillRefusal.RowFailure(statement.Metrics, failure) is null)
        {
            original.Data[nameof(SqlOutputSpool)] = failure;
            ExceptionDispatchInfo.Throw(original); throw;
        }
        catch (SqlExecutionException failure) when (spillOwner is not null && SqlWindowInputSpool.IsMemoryRefusal(failure))
        {
            memory.CancelOutput();
            var original = memory.SpillRefusal ?? failure;
            if (expressionsStarted && !CanRestartWindow(plan) || outputStarted && !CanRestartWindowOutput(plan))
            {
                if (!ReferenceEquals(original, failure)) { original.Data[nameof(SqlWindowInputSpool)] = failure; }
                ExceptionDispatchInfo.Throw(original); throw;
            }
            try
            {
                // No input expression is re-run. A safe retry discards only stage-local
                // computation and restores the shared work counter before computing once.
                using var source = new SqlWindowInputSpool(statement.Metrics, _definitions.StatementMemoryBudget, spillOwner, cancellationToken);
                foreach (var row in rows) { source.Append(row[..plan.InputWidth], cancellationToken); }
                for (int i = copied; i < input!.Rows.Count; i++) { source.Append(input.Rows[i], cancellationToken); }
                rows.Clear(); rows.Capacity = 0; input.ClearRows();
                keys = null; sorted = WindowPartitionOrder.Empty; collations = null; keyBytes = 0;
                // Positional bindings cover the whole statement, including a
                // subsequent handoff from row evaluation to a file.
                if (memory is not SqlWindowMemory.Positional) { frameOffsets.Clear(); }
                statement.Metrics.RestoreWindowFrameWorkVisits(previousVisits);
                if (statement.Metrics.IsAnalyzing)
                {
                    foreach (var group in plan.Groups)
                    {
                        ClearWork(statement.Metrics.Analysis(group)); ClearWork(statement.Metrics.Analysis(group.Functions));
                        foreach (var function in group.Functions) { ClearWork(statement.Metrics.Analysis(function)); }
                    }
                }
                return await PreserveWindowRefusalAsync(SpillWindowStageAsync(source, plan, width, spillOwner,
                    statement, cancellationToken, memory, evaluator, rows, frameOffsets, ComputePartitionAsync, FrameOffsetAsync, BindPartition), original, statement.Metrics).ConfigureAwait(false);
            }
            catch (SqlExecutionException refused) when (!ReferenceEquals(refused, original) && SqlWindowInputSpool.IsMemoryRefusal(refused))
            {
                if (SqlOperatorSpillRefusal.RowFailure(statement.Metrics, refused) is not null) { throw; }
                original.Data[nameof(SqlWindowInputSpool)] = refused; ExceptionDispatchInfo.Throw(original); throw;
            }
            catch (StorageTempException temp) when (temp.Code is StorageTempException.EngineQuotaCode or
                StorageTempException.StatementQuotaCode or StorageTempException.FreeSpaceCode)
            {
                if (SqlOperatorSpillRefusal.RowFailure(statement.Metrics, temp) is { } rowFailure) { throw rowFailure; }
                original.Data[nameof(SqlWindowInputSpool)] = temp; ExceptionDispatchInfo.Throw(original); throw;
            }
        }

        void ReserveKeys(long bytes) { memory.Reserve(bytes); keyBytes += bytes; }

        void ReleaseKeys()
        {
            foreach (var key in keys!) { foreach (var value in key) { if (value is not null) { memory.ReleaseValue(value); } } }
            keys = null; collations = null; memory.Release(keyBytes); keyBytes = 0;
        }

        static void ClearWork(SqlOperatorWork? work)
        { if (work is not null) { work.Candidates = 0; work.WindowTransitions = 0; work.WindowInverseTransitions = 0; work.WindowBoundaryVisits = 0; } }

        void BindPartition(WindowPartitionOrder indexes, object?[][]? partitionKeys, Collation[]? resolved)
        { sorted = indexes; keys = partitionKeys; collations = resolved; }

        object?[] RowAt(int position) => sorted.Disk is { } disk ? disk.ReadRow(position) : rows[sorted.Indexes[position]];

        object? KeyAt(int position, int column) => sorted.Disk is { } disk ? disk.ReadKey(position, column) : keys![sorted.Indexes[position]][column];

        bool SameKeys(int a, int b, int length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int k = 0; k < length; k++)
            {
                var left = KeyAt(a, k); var right = KeyAt(b, k);
                if (left is null ? right is not null : right is null || SqlValueComparer.Compare(left, right, collations![k]) != 0) { return false; }
            }
            return true;
        }

        async Task ComputePartitionAsync(int start, int end, SqlWindowGroup group, Action<long> reserveScratch)
        {
            int size = end - start;
            var buckets = new long?[group.Functions.Count];
            var accumulators = new SqlAggregateAccumulator?[group.Functions.Count];
            var nextInputs = new int[group.Functions.Count];
            var previousStarts = new int[group.Functions.Count];
            var previousEnds = new int[group.Functions.Count];
            Array.Fill(previousStarts, -1);
            Array.Fill(previousEnds, -1);
            var results = new object?[group.Functions.Count];
            reserveScratch(96L + (sorted.Disk?.AdditionalScratch ?? 8L * (size + 1)) + 80L * group.Functions.Count);
            var peerGroups = sorted.Disk is null ? new int[size] : [];
            var groupStarts = sorted.Disk is null ? new int[size + 1] : [];
            int groupCount = 0;
            for (int at = start; at < end && sorted.Disk is null; at++)
            {
                if (at == start || !SameKeys(at - 1, at, group.Partition.Count + group.Ordering.Count)) { groupStarts[groupCount++] = at; }
                peerGroups[at - start] = groupCount - 1;
            }
            if (sorted.Disk is null) { groupStarts[groupCount] = end; }
            var rangeHeads = new int[group.Functions.Count];
            var rangeTails = new int[group.Functions.Count];
            Array.Fill(rangeHeads, start); Array.Fill(rangeTails, start);
            var cached = new object?[group.Functions.Count][];
            var evaluated = new bool[group.Functions.Count][];
            var moving = new SqlMovingWindowState[group.Functions.Count][];
            var previousFrames = new WindowMembers[group.Functions.Count];
            Array.Fill(nextInputs, start);
            for (int f = 0; f < group.Functions.Count; f++)
            {
                var function = group.Functions[f];
                if (function.Name != "NTILE") { continue; }
                var firstRow = RowAt(start);
                await PrepareSubqueriesAsync(function.Arguments[0], firstRow, statement, cancellationToken).ConfigureAwait(false);
                var value = evaluator.Evaluate(function.Arguments[0], firstRow);
                if (value is null) { continue; }
                buckets[f] = WindowInteger(value, function);
                if (buckets[f] <= 0) { throw new SqlExecutionException("CS05078", ErrorMessages.WindowBucketCount, location: function.Expression.Location); }
            }
            long dense = 0;
            int peerStart = start;
            while (peerStart < end)
            {
                int peerEnd = peerStart + 1;
                if (sorted.Disk is { } paged) { peerEnd = paged.PeerEnd(peerStart); }
                else { while (peerEnd < end && SameKeys(peerStart, peerEnd, group.Partition.Count + group.Ordering.Count)) { peerEnd++; } }
                dense++;
                for (int position = peerStart; position < peerEnd; position++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var row = sorted.Disk?.BeginRow(position) ?? RowAt(position);
                    for (int f = 0; f < group.Functions.Count; f++)
                    {
                        var function = group.Functions[f];
                        var (frameStart, frameEnd) = FrameBounds(function, f, position, start, end, peerStart, peerEnd);
                        var members = Members(function, frameStart, frameEnd, position, peerStart, peerEnd);
                        object? result = function.Aggregate is not null
                            ? await AggregateFrameAsync(function, f, members).ConfigureAwait(false)
                            : function.Name is "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE"
                                ? await ValueFrameAsync(function, position, members).ConfigureAwait(false)
                                : function.Name switch
                                {
                                    "ROW_NUMBER" => (long)(position - start + 1),
                                    "RANK" => (long)(peerStart - start + 1),
                                    "DENSE_RANK" => dense,
                                    "PERCENT_RANK" => size == 1 ? 0d : (double)(peerStart - start) / (size - 1),
                                    "CUME_DIST" => (double)(peerEnd - start) / size,
                                    "NTILE" => buckets[f] is { } count ? Tile(position - start, size, count) : null,
                                    _ => await NavigateAsync(function, position, start, end).ConfigureAwait(false),
                                };
                        if (function.Aggregate is not null) { sorted.Disk?.RetainCachedResult(f, result, memory); }
                        if (result is not null) { memory.RetainValue(result); }
                        row[function.Ordinal] = result;
                    }
                    if (sorted.Disk is { } spool)
                    {
                        spool.Emit(row, group);
                        foreach (var function in group.Functions)
                        { if (row[function.Ordinal] is { } value) { memory.ReleaseValue(value); } }
                    }
                }
                peerStart = peerEnd;
            }
            for (int i = 0; i < accumulators.Length; i++)
            {
                if (accumulators[i] is not null) { ReleaseWindowAggregateState(accumulators[i]!); memory.Release(256); }
                if (cached[i] is { } values) { foreach (var value in values) { if (value is not null) { memory.ReleaseValue(value); } } }
            }

            (int Start, int End) FrameBounds(SqlWindowFunction function, int index, int position, int partitionStart, int partitionEnd, int peerFirst, int peerLast)
            {
                if (function.Frame is not { } frame) { return (partitionStart, peerLast); }
                var offsets = frameOffsets[frame];
                return (Bound(frame.Syntax.Start, offsets.Start, false), Bound(frame.Syntax.End, offsets.End, true));

                int Bound(SqlWindowFrameBound bound, object offset, bool ending)
                {
                    if (bound.Kind == SqlWindowFrameBoundKind.UnboundedPreceding) { return partitionStart; }
                    if (bound.Kind == SqlWindowFrameBoundKind.UnboundedFollowing) { return partitionEnd; }
                    if (bound.Kind == SqlWindowFrameBoundKind.CurrentRow)
                    { return frame.Syntax.Mode == SqlWindowFrameMode.Rows ? position + (ending ? 1 : 0) : ending ? peerLast : peerFirst; }
                    if (frame.Syntax.Mode == SqlWindowFrameMode.Range)
                    {
                        var ordering = group.Ordering[0];
                        int key = group.Partition.Count;
                        var basis = KeyAt(position, key);
                        int cursor = ending ? rangeTails[index] : rangeHeads[index];
                        bool subtract = (bound.Kind == SqlWindowFrameBoundKind.Preceding) != ordering.IsDescending;
                        bool less = ending != ordering.IsDescending;
                        while (cursor < partitionEnd)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (statement.Metrics.Analysis(function) is { } boundary) { boundary.WindowBoundaryVisits++; }
                            var value = KeyAt(cursor, key);
                            // NULL bases have a peer-only boundary. NULL candidates use
                            // sort placement rather than the key domain's in_range.
                            bool inRange = basis is null ? ending ? cursor < peerLast : cursor >= peerFirst
                                : value is null ? ending ? ordering.NullsFirst : !ordering.NullsFirst
                                : SqlWindowRange.InRange(value, basis, offset, subtract, less);
                            if (ending ? !inRange : inRange) { break; }
                            cursor++;
                        }
                        if (ending) { rangeTails[index] = cursor; } else { rangeHeads[index] = cursor; }
                        return cursor;
                    }
                    if (frame.Syntax.Mode == SqlWindowFrameMode.Groups && sorted.Disk is { } disk)
                    { return disk.GroupBound(index, ending, peerFirst, (long)offset, bound.Kind == SqlWindowFrameBoundKind.Preceding); }
                    decimal target = (frame.Syntax.Mode == SqlWindowFrameMode.Groups ? peerGroups[position - partitionStart] : position) +
                        (bound.Kind == SqlWindowFrameBoundKind.Preceding ? -(decimal)(long)offset : (long)offset) + (ending ? 1 : 0);
                    return frame.Syntax.Mode == SqlWindowFrameMode.Groups ? groupStarts[(int)Math.Clamp(target, 0, groupCount)]
                        : (int)Math.Clamp(target, partitionStart, partitionEnd);
                }
            }

            async Task<object?> MovingFrameAsync(SqlWindowFunction function, int index, WindowMembers members)
            {
                var aggregate = function.Aggregate!;
                if (moving[index] is null)
                {
                    reserveScratch(120L + 8L * size + ((size + 7L) & ~7L));
                    cached[index] = new object?[size]; evaluated[index] = new bool[size];
                    int segments = function.Frame?.Syntax.Exclusion is null or SqlWindowExclusion.NoOthers ? 1 : 3;
                    moving[index] = new SqlMovingWindowState[segments];
                    for (int segment = 0; segment < segments; segment++)
                    { moving[index][segment] = new SqlMovingWindowState(function.Name, aggregate.Collation.Resolve(_subqueryValues), cached[index], reserveScratch, aggregate.Function is SqlStatisticsFunction && function.Type is DatabaseType.Float32 or DatabaseType.Float64); }
                }
                for (int segment = 0; segment < moving[index].Length; segment++)
                {
                    var state = moving[index][segment];
                    var (left, right) = members.Range(segment);
                    left -= start; right -= start;
                    while (state.First < Math.Min(left, state.Last))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (statement.Metrics.Analysis(function) is { } inverse) { inverse.WindowInverseTransitions++; }
                        state.Remove(state.First++);
                    }
                    if (state.Last < left) { state.First = state.Last = left; }
                    while (state.Last < right)
                    {
                        int at = state.Last++;
                        if (!evaluated[index][at])
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (statement.Metrics.Analysis(function) is { } work) { work.Candidates++; }
                            var inputRow = RowAt(start + at);
                            await PrepareSubqueriesAsync(aggregate.Filter, inputRow, statement, cancellationToken).ConfigureAwait(false);
                            if (evaluator.Matches(aggregate.Filter, inputRow))
                            {
                                memory.PreparingArguments = true;
                                foreach (var argument in aggregate.Arguments)
                                { await PrepareSubqueriesAsync(argument, inputRow, statement, cancellationToken).ConfigureAwait(false); }
                                memory.PreparingArguments = false;
                                object? value = aggregate.Arguments.Length == 0 || IsCountedLargeValue(aggregate, inputRow)
                                    ? SqlMovingWindowState.CountedRow : evaluator.Evaluate(aggregate.Arguments[0], inputRow);
                                if (value is not null) { memory.RetainValue(value); }
                                cached[index][at] = value;
                            }
                            evaluated[index][at] = true;
                        }
                        if (statement.Metrics.Analysis(function) is { } transition) { transition.WindowTransitions++; }
                        state.Add(at);
                    }
                    state.First = left;
                }
                previousStarts[index] = members.First; previousEnds[index] = members.Last;
                return results[index] = NormalizeGroupValue(SqlMovingWindowState.Result(moving[index]), function.Type);
            }

            async Task<object?> AggregateFrameAsync(SqlWindowFunction function, int index, WindowMembers members)
            {
                if (previousStarts[index] >= 0 && previousFrames[index] == members) { return results[index]; }
                int first = members.First, last = members.Last;
                previousFrames[index] = members;
                var aggregate = function.Aggregate!;
                // PostgreSQL nodeWindowAgg.c:3002-3033: inverse transitions must
                // not suppress calls that the restart path would evaluate again.
                bool restartSensitive = aggregate.Arguments.Exists(WindowRestartSensitive) || WindowRestartSensitive(aggregate.Filter);
                bool ignoresOrdering = SqlStandardLibrary.IgnoresWindowOrdering(aggregate.Function);
                if (ignoresOrdering && !restartSensitive)
                {
                    if (sorted.Disk is { } disk)
                    {
                        results[index] = await disk.MovingFrameAsync(this, function, index, members, evaluator,
                            statement, reserveScratch).ConfigureAwait(false);
                        previousStarts[index] = first;
                        return results[index];
                    }
                    return await MovingFrameAsync(function, index, members).ConfigureAwait(false);
                }
                var collation = aggregate.Collation.Resolve(_subqueryValues);
                bool orderedInput = aggregate.OrderBy.Count > 0 && !ignoresOrdering;
                bool incremental = !orderedInput && SqlStandardLibrary.Contains(aggregate.Function) && function.Frame?.Syntax.Exclusion is not (SqlWindowExclusion.CurrentRow or SqlWindowExclusion.Group or SqlWindowExclusion.Ties);
                bool recomputing = !incremental || previousStarts[index] >= 0 && previousStarts[index] != first;
                SqlAggregateAccumulator accumulator;
                if (incremental)
                {
                    // Keep transitions while the frame head stays put, including a bounded
                    // PRECEDING head clamped to the partition start. Without an inverse
                    // transition a moved head requires a fresh aggregate over the new frame.
                    if (accumulators[index] is not null && previousStarts[index] != first)
                    { ReleaseWindowAggregateState(accumulators[index]!); accumulators[index] = null; memory.Release(256); }
                    if (accumulators[index] is null) { nextInputs[index] = first; }
                    accumulator = accumulators[index] ??= Create();
                }
                else { accumulator = Create(); }
                long retained = orderedInput ? 128L + 96L * aggregate.OrderBy.Count : 0;
                memory.Reserve(retained);
                object? completed = null;
                GroupAggregateState? ordered = null;
                try
                {
                    ordered = !orderedInput ? null : sorted.Disk is { } disk
                        ? new SpilledOrderedFrame(this, disk.Output, group, statement, evaluator, cancellationToken,
                            accumulator, aggregate, memory)
                        : new GroupAggregateState(accumulator, aggregate, _subqueryValues);
                    for (int segment = 0; segment < 3; segment++)
                    {
                        var range = members.Range(segment);
                        for (int inputPosition = Math.Max(range.First, incremental ? nextInputs[index] : range.First); inputPosition < range.Last; inputPosition++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (recomputing) { statement.Metrics.RecordWindowFrameRecomputation(); }
                            if (statement.Metrics.Analysis(function) is { } work) { work.Candidates++; }
                            var inputRow = RowAt(inputPosition);
                            // A restart can begin on the very row the preceding frame
                            // visited last. Give its correlated subplans and prepared
                            // branch predicates a fresh evaluation even in that case.
                            if (recomputing && restartSensitive && _subqueryValues is { HasCorrelatedQueries: true } frame)
                            { frame.BeginRow([], RecursiveState?.Memory); }
                            await PrepareSubqueriesAsync(aggregate.Filter, inputRow, statement, cancellationToken).ConfigureAwait(false);
                            if (!evaluator.Matches(aggregate.Filter, inputRow)) { continue; }
                            memory.PreparingArguments = true;
                            foreach (var argument in aggregate.Arguments)
                            { await PrepareSubqueriesAsync(argument, inputRow, statement, cancellationToken).ConfigureAwait(false); }
                            memory.PreparingArguments = false;
                            if (orderedInput)
                            {
                                foreach (var order in aggregate.OrderBy)
                                { await PrepareSubqueriesAsync(order.Key, inputRow, statement, cancellationToken).ConfigureAwait(false); }
                            }
                            if (ordered is null) { AddRow(accumulator, aggregate, collation, evaluator, inputRow, cancellationToken, statement.TransactionStart); }
                            else
                            {
                                retained += AddAggregateInput(ordered, aggregate, collation, evaluator, inputRow,
                                    cancellationToken, statement.TransactionStart, memory);
                            }
                        }
                    }
                    if (ordered is SpilledOrderedFrame orderedFrame)
                    { await orderedFrame.FinishAsync(collation).ConfigureAwait(false); }
                    else if (ordered?.Inputs is { } inputs)
                    {
                        foreach (var inputRow in SortRows(inputs, ordered.Ordering, evaluator, cancellationToken))
                        { AddAggregateValues(accumulator, aggregate, collation, inputRow, cancellationToken, statement.TransactionStart); }
                    }
                    nextInputs[index] = Math.Max(first, last);
                    previousStarts[index] = first;
                    previousEnds[index] = last;
                    completed = NormalizeGroupValue(incremental ? accumulator.ReadWindowResult(cancellationToken).ToObject() : aggregate.Finish(accumulator, cancellationToken), function.Type);
                    // The finished cell overlaps input/sort buffers and the native builder.
                    // Admit that peak before releasing scratch; the caller retains its cell.
                    if (completed is not null) { memory.RetainValue(completed); }
                    return results[index] = completed;
                }
                finally
                {
                    (ordered as SpilledOrderedFrame)?.Dispose();
                    if (completed is not null) { memory.ReleaseValue(completed); }
                    memory.Release(retained);
                    if (!incremental) { ReleaseWindowAggregateState(accumulator); memory.Release(256); }
                }

                SqlAggregateAccumulator Create()
                {
                    memory.Reserve(256);
                    return aggregate.Function is SqlStringAggregateFunction text
                        ? text.CreateWindowAccumulator(memory)
                        : aggregate.Function.CreateAccumulator(new SqlFunctionContext(aggregate.Database, collation, cancellationToken, statement.TransactionStart));
                }
            }
        }

        async Task<object> FrameOffsetAsync(SqlBoundExpression? offset, SqlWindowFrameMode mode)
        {
            if (offset is null) { return 0; }
            await PrepareSubqueriesAsync(offset, [], statement, cancellationToken).ConfigureAwait(false);
            return ValidateWindowOffset(evaluator.Evaluate(offset, []), mode);
        }

        async Task<object?> ValueFrameAsync(SqlWindowFunction function, int position, WindowMembers members)
        {
            long nth = 1;
            if (function.Name == "NTH_VALUE")
            {
                var current = RowAt(position);
                await PrepareSubqueriesAsync(function.Arguments[1], current, statement, cancellationToken).ConfigureAwait(false);
                var value = evaluator.Evaluate(function.Arguments[1], current);
                if (value is null) { return null; }
                nth = WindowInteger(value, function);
                if (nth <= 0) { throw new SqlExecutionException("CS05082", ErrorMessages.WindowNthPositive, location: function.Expression.Location); }
            }
            bool reverse = function.Name == "LAST_VALUE";
            bool ignore = function.Expression.NullTreatment == SqlWindowNullTreatment.Ignore;
            for (int part = reverse ? 2 : 0; reverse ? part >= 0 : part < 3; part += reverse ? -1 : 1)
            {
                var (first, last) = members.Range(part);
                if (!ignore)
                {
                    if (nth > last - first) { nth -= last - first; continue; }
                    int target = reverse ? last - (int)nth : first + (int)nth - 1;
                    var row = RowAt(target);
                    await PrepareSubqueriesAsync(function.Arguments[0], row, statement, cancellationToken).ConfigureAwait(false);
                    return NormalizeGroupValue(evaluator.Evaluate(function.Arguments[0], row), function.Type);
                }
                for (int at = reverse ? last - 1 : first; reverse ? at >= first : at < last; at += reverse ? -1 : 1)
                {
                    var row = RowAt(at);
                    await PrepareSubqueriesAsync(function.Arguments[0], row, statement, cancellationToken).ConfigureAwait(false);
                    var value = evaluator.Evaluate(function.Arguments[0], row);
                    if (value is not null && --nth == 0) { return NormalizeGroupValue(value, function.Type); }
                }
            }
            return null;
        }

        async Task<object?> NavigateAsync(SqlWindowFunction function, int position, int start, int end)
        {
            var args = function.Arguments;
            var current = RowAt(position);
            long offset = 1;
            if (args.Count > 1)
            {
                await PrepareSubqueriesAsync(args[1], current, statement, cancellationToken).ConfigureAwait(false);
                var value = evaluator.Evaluate(args[1], current);
                if (value is null) { return null; }
                offset = WindowInteger(value, function);
            }
            // Decimal arithmetic prevents Int64.MinValue negation or index-add overflow.
            decimal target = position + (function.Name == "LEAD" ? (decimal)offset : -(decimal)offset);
            object? result;
            if (function.Expression.NullTreatment == SqlWindowNullTreatment.Ignore && offset != 0)
            {
                decimal remaining = Math.Abs((decimal)offset);
                int direction = (function.Name == "LEAD" ? 1 : -1) * (offset < 0 ? -1 : 1);
                int at = position;
                while (at + direction >= start && at + direction < end)
                {
                    at += direction;
                    var candidate = RowAt(at);
                    await PrepareSubqueriesAsync(args[0], candidate, statement, cancellationToken).ConfigureAwait(false);
                    var value = evaluator.Evaluate(args[0], candidate);
                    if (value is not null && --remaining == 0) { return NormalizeGroupValue(value, function.Type); }
                }
                target = end;
            }
            if (target >= start && target < end)
            {
                var targetRow = RowAt((int)target);
                await PrepareSubqueriesAsync(args[0], targetRow, statement, cancellationToken).ConfigureAwait(false);
                result = evaluator.Evaluate(args[0], targetRow);
            }
            else if (args.Count > 2)
            {
                await PrepareSubqueriesAsync(args[2], current, statement, cancellationToken).ConfigureAwait(false);
                result = evaluator.Evaluate(args[2], current);
            }
            else { result = null; }
            return NormalizeGroupValue(result, function.Type);
        }
    }

    private static object ValidateWindowOffset(object? value, SqlWindowFrameMode mode)
    {
        if (value is null) { throw new SqlExecutionException("CS02071", ErrorMessages.WindowFrameNull); }
        if (mode == SqlWindowFrameMode.Range) { SqlWindowRange.ValidateOffset(value); return value; }
        long number = value switch
        {
            sbyte n => n,
            short n => n,
            int n => n,
            long n => n,
            _ => throw new SqlExecutionException("CS02070", ErrorMessages.WindowFrameInteger),
        };
        if (number < 0) { throw new SqlExecutionException("CS02072", ErrorMessages.WindowFrameNegative); }
        return number;
    }

    internal static bool WindowRestartSensitive(SqlBoundExpression? expression)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is null) { return false; }
        if (expression is SqlBoundSequence or SqlBoundSubquery or SqlBoundInSubquery or SqlBoundQuantifiedComparison
            or SqlBoundCall { Function.Volatility: SqlFunctionVolatility.Volatile }) { return true; }
        if (expression is SqlBoundCase choice)
        {
            if (WindowRestartSensitive(choice.Input) || WindowRestartSensitive(choice.ElseResult)) { return true; }
            foreach (var when in choice.Whens)
            { if (WindowRestartSensitive(when.Condition) || WindowRestartSensitive(when.Result)) { return true; } }
        }
        if (expression is SqlBoundLogical logical && logical.Operands.Exists(WindowRestartSensitive)) { return true; }
        if (expression is SqlBoundCoalesce coalesce && coalesce.Arguments.Exists(WindowRestartSensitive)) { return true; }
        return AnyChild(expression, WindowRestartSensitive);
    }

    private static WindowMembers Members(SqlWindowFunction function, int first, int last, int position, int peerFirst, int peerLast)
    {
        last = Math.Max(first, last);
        var exclusion = function.Frame?.Syntax.Exclusion ?? SqlWindowExclusion.NoOthers;
        if (exclusion == SqlWindowExclusion.NoOthers) { return new(first, last, last, last, last, last); }
        int excludedFirst = exclusion == SqlWindowExclusion.CurrentRow ? position : peerFirst;
        int excludedLast = exclusion == SqlWindowExclusion.CurrentRow ? position + 1 : peerLast;
        int middleFirst = exclusion == SqlWindowExclusion.Ties ? Math.Clamp(position, first, last) : last;
        int middleLast = exclusion == SqlWindowExclusion.Ties ? Math.Clamp(position + 1, first, last) : last;
        return new(first, last, Math.Clamp(excludedFirst, first, last), Math.Clamp(excludedLast, first, last), middleFirst, middleLast);
    }

    private readonly record struct WindowMembers(int First, int Last, int ExcludedFirst, int ExcludedLast, int MiddleFirst, int MiddleLast)
    {
        internal (int First, int Last) Range(int segment) => segment switch
        {
            0 => (First, ExcludedFirst),
            1 => (MiddleFirst, MiddleLast),
            _ => (ExcludedLast, Last),
        };
    }

    private static long WindowInteger(object value, SqlWindowFunction function) => value switch
    {
        sbyte number => number,
        short number => number,
        int number => number,
        long number => number,
        _ => throw new SqlExecutionException(function.Name == "NTH_VALUE" ? "CS02073" : "CS02068",
            function.Name == "NTH_VALUE" ? ErrorMessages.WindowNthInteger : ErrorMessages.WindowIntegerArgument, location: function.Expression.Location),
    };

    private static int Tile(int index, int rows, long buckets)
    {
        long small = rows / buckets;
        long largeCount = rows % buckets;
        long largeRows = (small + 1) * largeCount;
        return checked((int)(index < largeRows ? index / (small + 1) + 1 : largeCount + (index - largeRows) / small + 1));
    }

    internal static int CompareWindowKey(object? a, object? b, SqlBoundOrdering ordering, Collation collation)
        => a is null ? b is null ? 0 : ordering.NullsFirst ? -1 : 1
            : b is null ? ordering.NullsFirst ? 1 : -1
            : (ordering.IsDescending ? -1 : 1) * Math.Sign(SqlValueComparer.Compare(a, b, collation));
    private static void ReleaseWindowAggregateState(SqlAggregateAccumulator accumulator)
    {
        SqlStringAggregateFunction.ReleaseWindowState(accumulator);
        SqlJsonAggregateFunction.ReleaseState(accumulator);
        SqlArrayAggregateFunction.ReleaseState(accumulator);
    }
}
