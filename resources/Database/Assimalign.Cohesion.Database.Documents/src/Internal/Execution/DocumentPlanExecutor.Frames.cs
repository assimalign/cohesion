using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    private static async ValueTask ApplyFrameAsync(OqlWindowExpression window, OqlWindowFunctionKind kind, long offset,
        OqlWindowFrame? frame, bool ordered, List<EvaluatedRow> rows, int[] indexes, int start, int count, Comparison<int> comparePeers,
        Dictionary<OqlWindowExpression, object?>[] results, DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext nested,
        DocumentAggregateMemory.Reservation retained, CancellationToken cancellationToken)
    {
        using var partition = evaluator.Memory.Reserve();
        if (!nested.SkipWindowCharge(DocumentWindowCharge.FrameState)) { partition.Charge(512); }
        using var scratch = evaluator.Memory.Reserve();
        bool ratio = kind == OqlWindowFunctionKind.RatioToReport;
        bool whole = frame is null ? !ordered || ratio :
            frame.Start.Kind == OqlWindowBoundKind.UnboundedPreceding && frame.End.Kind == OqlWindowBoundKind.UnboundedFollowing;
        bool prefix = frame is null || frame.Start.Kind == OqlWindowBoundKind.UnboundedPreceding;
        bool navigation = kind is OqlWindowFunctionKind.Lag or OqlWindowFunctionKind.Lead;
        bool fromLast = kind is OqlWindowFunctionKind.LastValue or OqlWindowFunctionKind.Lag || window.From?.Last == true;
        long nth = kind == OqlWindowFunctionKind.NthValue ? DocumentPlanner.WindowInteger(window.Call.Arguments[1], true) : 1;
        using var fold = kind == OqlWindowFunctionKind.None || ratio ?
            new DocumentExpressionEvaluator.WindowFold(evaluator, window.Call, ratio, nested, partition) : null;
        bool callback = fold?.RequiresRestart == true;
        bool restart = !whole && (!prefix || callback);
        int advanced = 0, previousEnd = -1;
        object? cached = null;
        int peerStart = 0, peerEnd = 0;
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
            if (position == peerEnd && !whole && !navigation && (frame is null || frame.Unit == OqlWindowFrameUnit.Range))
            {
                peerStart = position;
                peerEnd = position + 1;
                while (peerEnd < count)
                {
                    nested.ConsumeWork(cancellationToken);
                    if (comparePeers(indexes[start + position], indexes[start + peerEnd]) != 0) { break; }
                    peerEnd++;
                }
            }
            int first = whole ? 0 : Boundary(frame?.Start, true, position);
            int end = whole ? count : Boundary(frame?.End, false, position);
            bool shared = false;
            object? value;
            try
            {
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
                        var selected = await SelectAsync(first, end, nth).ConfigureAwait(false);
                        cached = selected.Value is DocumentMissing ? null : selected.Value;
                    }
                    value = cached;
                }
                else
                {
                    shared = !restart && end == previousEnd;
                    if (!shared)
                    {
                        if (restart) { advanced = first; }
                        if (first < end && (restart || advanced == 0)) { fold.Reset(); }
                        while (advanced < end)
                        {
                            Visit(restart && callback);
                            var row = rows[indexes[start + advanced++]];
                            await fold.AddAsync(row.Document, row.Group, scratch).ConfigureAwait(false);
                        }
                        cached = fold.Result(first >= end, whole || restart || end == count, scratch);
                        previousEnd = end;
                    }
                    value = cached;
                    if (ratio)
                    {
                        shared = false;
                        if (cached is decimal sum && sum != 0)
                        {
                            var numerator = await ReadAsync(window.Call.Arguments[0], position, false).ConfigureAwait(false);
                            value = numerator is decimal or long ? DocumentExpressionEvaluator.Number(numerator) / sum : null;
                        }
                        else { value = null; }
                    }
                }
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
                if (fold is not null && (whole || restart || end == count)) { fold.ReleaseState(); }
            }
            finally { scratch.Rewind(0); }
        }

        // Half-open positions let either boundary clamp to 0 or count without overflowing Int64.
        int Boundary(OqlWindowBound? bound, bool lower, int position)
        {
            var category = bound?.Kind ?? (lower ? OqlWindowBoundKind.UnboundedPreceding : OqlWindowBoundKind.CurrentRow);
            switch (category)
            {
                case OqlWindowBoundKind.UnboundedPreceding: return 0;
                case OqlWindowBoundKind.UnboundedFollowing: return count;
                case OqlWindowBoundKind.Preceding:
                    if (bound!.Offset > position) { return 0; }
                    return position - (int)bound.Offset + (lower ? 0 : 1);
                case OqlWindowBoundKind.Following:
                    if (bound!.Offset >= count - position) { return count; }
                    return position + (int)bound.Offset + (lower ? 0 : 1);
                default:
                    if (frame?.Unit == OqlWindowFrameUnit.Rows) { return position + (lower ? 0 : 1); }
                    return lower ? peerStart : peerEnd;
            }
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

        async ValueTask<(bool Found, object? Value)> SelectAsync(int first, int end, long index)
        {
            if (valuedCounts is not null)
            {
                first = first == 0 ? 0 : valuedCounts[first - 1];
                end = end == 0 ? 0 : valuedCounts[end - 1];
            }
            if (index > end - first) { return (false, null); }
            int at = fromLast ? end - (int)index : first + ((int)index - 1);
            if (valuedInputs is not null) { return (true, valuedInputs[at]); }
            return (true, await ReadAsync(window.Call.Arguments[0], at, true).ConfigureAwait(false));
        }
    }
}
