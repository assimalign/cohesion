using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    private static async ValueTask ApplyFrameAsync(OqlWindowExpression window, OqlWindowFunctionKind kind, long offset,
        OqlWindowFrame? frame, OqlOrdering? order, object?[][] ordering, List<EvaluatedRow> rows, int[] indexes, int start, int count, Comparison<int> comparePeers,
        Dictionary<OqlWindowExpression, object?>[] results, DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext nested,
        DocumentAggregateMemory.Reservation retained, CancellationToken cancellationToken)
    {
        using var partition = evaluator.Memory.Reserve();
        if (!nested.SkipWindowCharge(DocumentWindowCharge.FrameState)) { partition.Charge(512); }
        using var scratch = evaluator.Memory.Reserve();
        bool ratio = kind == OqlWindowFunctionKind.RatioToReport;
        int slots = DocumentWindowIntervals.SlotCount(frame?.Exclusion);
        bool whole = frame is null ? order is null || ratio : slots == 1 &&
            frame.Start.Kind == OqlWindowBoundKind.UnboundedPreceding && frame.End.Kind == OqlWindowBoundKind.UnboundedFollowing;
        bool prefix = slots == 1 && (frame is null || frame.Start.Kind == OqlWindowBoundKind.UnboundedPreceding);
        bool navigation = kind is OqlWindowFunctionKind.Lag or OqlWindowFunctionKind.Lead;
        bool fromLast = kind is OqlWindowFunctionKind.LastValue or OqlWindowFunctionKind.Lag || window.From?.Last == true;
        long nth = kind == OqlWindowFunctionKind.NthValue ? DocumentPlanner.WindowInteger(window.Call.Arguments[1], true) : 1;
        using var fold = kind == OqlWindowFunctionKind.None || ratio ?
            new DocumentExpressionEvaluator.WindowFold(evaluator, window.Call, ratio, nested, partition) : null;
        bool callback = fold?.RequiresRestart == true;
        bool forced = fold is not null && !callback && nested.SkipWindowCharge(DocumentWindowCharge.ForceRestart);
        bool replay = forced || !whole && (!prefix || callback);
        var boundaries = whole || navigation ? null : new DocumentWindowBoundaries(frame, indexes, start, count,
            ordering, order, comparePeers, nested, partition, cancellationToken);
        using var movingMemory = replay && !forced && !callback && fold?.SupportsMoving == true ? evaluator.Memory.Reserve() : null;
        DocumentMovingWindowFold? moving = null;
        if (movingMemory is not null)
        {
            try
            {
                moving = fold!.CreateMoving(count, slots, movingMemory, scratch,
                    member => ReadAsync(window.Call.Arguments[0], member, true), cancellationToken);
            }
            catch (DocumentPlanningException error) when (CanFallBack(error)) { FallBack(); }
        }
        int advanced = 0, previousEnd = -1;
        object? cached = null;
        int[]? valuedCounts = null;
        object?[]? valuedInputs = null;
        object? previousIndexedResult = null;
        if (window.Nulls?.Ignore == true && !(navigation && offset == 0))
        {
            // Each count includes its row. Two counts locate any half-open frame in the dense values.
            if (!nested.SkipWindowCharge(DocumentWindowCharge.NullIndex))
            { partition.Charge(64L + (long)count * (sizeof(int) + IntPtr.Size)); }
            valuedCounts = new int[count];
            valuedInputs = new object?[count];
            int valuedCount = 0;
            for (int member = 0; member < count; member++)
            {
                var input = await ReadAsync(window.Call.Arguments[0], member, true).ConfigureAwait(false);
                if (input is not (null or DocumentMissing))
                {
                    partition.Adopt(scratch.Detach());
                    valuedInputs[valuedCount++] = input;
                }
                else { scratch.Rewind(0); }
                valuedCounts[member] = valuedCount;
            }
        }
        for (int position = 0; position < count; position++)
        {
            nested.ConsumeWork(cancellationToken);
            var intervals = boundaries is null ? new DocumentWindowIntervals(0, count, position, 0, count, null) : boundaries.Move(position);
            int end = intervals[0].End;
            bool shared = false;
            object? value;
            try
            {
                if (moving is not null)
                {
                    try
                    {
                        var (applied, aggregate) = intervals.Slots == 0 ? (true, fold!.Result(true, true, scratch)) :
                            await moving.TryMoveAsync(intervals).ConfigureAwait(false);
                        if (applied)
                        {
                            Bind(position, ratio ? await RatioAsync(aggregate, position).ConfigureAwait(false) : aggregate, false);
                            continue;
                        }
                        ReleaseMoving();
                    }
                    catch (DocumentPlanningException error) when (CanFallBack(error)) { FallBack(); }
                }
                if (navigation)
                {
                    if (offset == 0) { value = await ReadAsync(window.Call.Arguments[0], position, true).ConfigureAwait(false); }
                    else
                    {
                        (bool found, object? item) = await SelectAsync(fromLast ? 0 : position + 1, fromLast ? position : count, offset).ConfigureAwait(false);
                        value = found ? item : window.Call.Arguments.Count == 3 ?
                            await ReadAsync(window.Call.Arguments[2], position, false).ConfigureAwait(false) : null;
                    }
                }
                else if (fold is null)
                {
                    shared = whole && position > 0;
                    if (!shared)
                    {
                        var selected = await SelectFrameAsync(intervals, nth).ConfigureAwait(false);
                        cached = selected.Value is DocumentMissing ? null : selected.Value;
                    }
                    value = cached;
                }
                else
                {
                    if (intervals.Slots == 0)
                    {
                        value = fold.Result(true, true, scratch);
                    }
                    else if (replay)
                    {
                        value = await ReplayAsync(intervals).ConfigureAwait(false);
                    }
                    else
                    {
                        shared = end == previousEnd;
                        if (!shared)
                        {
                            if (end > 0 && advanced == 0) { fold.Reset(); }
                            while (advanced < end)
                            {
                                Visit(false);
                                var row = rows[indexes[start + advanced++]];
                                await fold.AddAsync(row.Document, row.Group, scratch).ConfigureAwait(false);
                            }
                            cached = fold.Result(end == 0, whole || end == count, scratch);
                            previousEnd = end;
                        }
                        value = cached;
                    }
                    if (ratio)
                    {
                        shared = false;
                        value = await RatioAsync(value, position).ConfigureAwait(false);
                    }
                }
                Bind(position, value, shared);
                if (fold is not null && (whole || replay || intervals.Slots > 0 && end == count)) { fold.ReleaseState(); }
            }
            finally { scratch.Rewind(0); }
        }

        bool CanFallBack(DocumentPlanningException error) => error.Diagnostics[0].Code == "CD05018" &&
            !nested.SkipWindowCharge(DocumentWindowCharge.DisableMovingFallback);

        void ReleaseMoving()
        {
            moving = null;
            movingMemory!.Rewind(0);
            scratch.Rewind(0);
        }

        void FallBack()
        {
            // Retry the same intervals. The result dictionary changes only after its charge succeeds.
            ReleaseMoving();
            nested.SkipWindowCharge(DocumentWindowCharge.MovingFallback);
        }

        void Bind(int position, object? value, bool shared)
        {
            if (!nested.SkipWindowCharge(DocumentWindowCharge.Result))
            {
                if (valuedInputs is not null)
                {
                    // The result dictionary already owns its reference slot. Only a new
                    // payload must survive disposal of the partition's input index.
                    if (value is not null && !ReferenceEquals(value, previousIndexedResult)) { retained.Retain(value); }
                    previousIndexedResult = value;
                }
                else if (shared) { retained.Charge(32); }
                else { retained.Retain(value); }
            }
            results[indexes[start + position]].Add(window, value);
        }

        async ValueTask<object?> RatioAsync(object? denominator, int position)
        {
            if (denominator is not decimal sum || sum == 0) { return null; }
            var numerator = await ReadAsync(window.Call.Arguments[0], position, false).ConfigureAwait(false);
            return numerator is decimal or long ? DocumentExpressionEvaluator.Number(numerator) / sum : null;
        }

        async ValueTask<object?> ReplayAsync(DocumentWindowIntervals intervals)
        {
            bool empty = true;
            for (int slot = 0; slot < intervals.Slots; slot++)
            {
                var (first, end) = intervals[slot];
                if (first == end) { continue; }
                if (empty) { fold!.Reset(); empty = false; }
                for (int member = first; member < end; member++)
                {
                    Visit(callback);
                    var row = rows[indexes[start + member]];
                    await fold!.AddAsync(row.Document, row.Group, scratch).ConfigureAwait(false);
                }
            }
            return fold!.Result(empty, true, scratch);
        }

        void Visit(bool capped)
        {
            if (!nested.SkipWindowCharge(DocumentWindowCharge.FrameVisit)) { nested.ConsumeWork(cancellationToken); }
            if (capped && !nested.SkipWindowCharge(DocumentWindowCharge.RestartVisit)) { evaluator.Memory.CountWindowRestart(window); }
        }

        ValueTask<object?> ReadAsync(OqlExpression expression, int position, bool visit)
        {
            if (visit) { Visit(false); }
            var row = rows[indexes[start + position]];
            return evaluator.ReadWindowInputAsync(expression, row.Document, row.Group, nested, scratch);
        }

        async ValueTask<(bool Found, object? Value)> SelectFrameAsync(DocumentWindowIntervals intervals, long index)
        {
            for (int i = 0; i < intervals.Slots; i++)
            {
                var (first, end) = intervals[fromLast ? intervals.Slots - 1 - i : i];
                int length = DensePosition(end) - DensePosition(first);
                if (index <= length) { return await SelectAsync(first, end, index).ConfigureAwait(false); }
                index -= length;
            }
            return (false, null);
        }

        int DensePosition(int position) => valuedCounts is null || position == 0 ? position : valuedCounts[position - 1];

        async ValueTask<(bool Found, object? Value)> SelectAsync(int first, int end, long index)
        {
            first = DensePosition(first);
            end = DensePosition(end);
            if (index > end - first) { return (false, null); }
            int at = fromLast ? end - (int)index : first + ((int)index - 1);
            if (valuedInputs is not null) { return (true, valuedInputs[at]); }
            return (true, await ReadAsync(window.Call.Arguments[0], at, true).ConfigureAwait(false));
        }
    }
}
