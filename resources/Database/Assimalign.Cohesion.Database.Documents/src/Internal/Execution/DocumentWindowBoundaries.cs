using System;
using System.Numerics;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

[global::System.Diagnostics.DebuggerDisplay("DocumentWindowBoundaries")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DocumentWindowBoundaries.DebugView))]
internal sealed class DocumentWindowBoundaries
{
    private readonly OqlWindowFrame? _frame;
    private readonly int[] _indexes;
    private readonly int _start;
    private readonly int _count;
    private readonly object?[][] _ordering;
    private readonly OqlOrdering? _order;
    private readonly Comparison<int> _comparePeers;
    private readonly DocumentNestedExecutionContext _nested;
    private readonly CancellationToken _cancellationToken;
    private readonly bool _needsPeers;
    private readonly bool _offsetRange;
    private readonly int[]? _groupStarts;
    private int _groups;
    private int _group = -1;
    private int _peerStart, _peerEnd;
    private int _lowerCursor, _upperCursor;

    internal DocumentWindowBoundaries(OqlWindowFrame? frame, int[] indexes, int start, int count, object?[][] ordering,
        OqlOrdering? order, Comparison<int> comparePeers, DocumentNestedExecutionContext nested,
        DocumentAggregateMemory.Reservation partition, CancellationToken cancellationToken)
    {
        _frame = frame;
        _indexes = indexes;
        _start = start;
        _count = count;
        _ordering = ordering;
        _order = order;
        _comparePeers = comparePeers;
        _nested = nested;
        _cancellationToken = cancellationToken;
        _needsPeers = frame?.Unit != OqlWindowFrameUnit.Rows || frame?.Exclusion is OqlWindowExclusion.Group or OqlWindowExclusion.Ties;
        _offsetRange = frame is { Unit: OqlWindowFrameUnit.Range, HasOffset: true };
        if (_offsetRange && !nested.SkipWindowCharge(DocumentWindowCharge.RangeCursors))
        {
            // Two cursors and scratch for exact base, offset, target and candidate coefficients.
            partition.Charge(768);
        }
        if (DocumentWindowIntervals.SlotCount(frame?.Exclusion) > 1 && !nested.SkipWindowCharge(DocumentWindowCharge.ExclusionIntervals))
        {
            partition.Charge(128);
        }
        if (frame?.Unit == OqlWindowFrameUnit.Groups)
        {
            if (!nested.SkipWindowCharge(DocumentWindowCharge.PeerIndex)) { partition.Charge(32L + count * (long)sizeof(int)); }
            _groupStarts = new int[count];
            _groups = 1;
            for (int i = 1; i < count; i++)
            {
                CountBoundaryWork();
                if (comparePeers(indexes[start + i - 1], indexes[start + i]) != 0) { _groupStarts[_groups++] = i; }
            }
        }
    }

    internal DocumentWindowIntervals Move(int position)
    {
        if (_needsPeers && position == _peerEnd)
        {
            _peerStart = position;
            if (_groupStarts is not null)
            {
                _group++;
                _peerEnd = _group + 1 == _groups ? _count : _groupStarts[_group + 1];
            }
            else
            {
                _peerEnd = position + 1;
                while (_peerEnd < _count)
                {
                    _nested.ConsumeWork(_cancellationToken);
                    if (_comparePeers(_indexes[_start + position], _indexes[_start + _peerEnd]) != 0) { break; }
                    _peerEnd++;
                }
            }
        }

        object? key = _offsetRange ? Key(position) : null;
        if (_offsetRange && !IsNullish(key) && !TryNumber(key, out _))
        {
            // No arithmetic boundary exists for this row. Leave both range cursors and
            // all moving states at the last valid frame, even for an unbounded other end.
            return default;
        }
        int first = Boundary(_frame?.Start, true, position, key);
        int end = Boundary(_frame?.End, false, position, key);
        return new DocumentWindowIntervals(first, end, position, _peerStart, _peerEnd, _frame?.Exclusion);
    }

    private int Boundary(OqlWindowBound? bound, bool lower, int position, object? key)
    {
        var kind = bound?.Kind ?? (lower ? OqlWindowBoundKind.UnboundedPreceding : OqlWindowBoundKind.CurrentRow);
        if (kind == OqlWindowBoundKind.UnboundedPreceding) { return 0; }
        if (kind == OqlWindowBoundKind.UnboundedFollowing) { return _count; }
        if (kind == OqlWindowBoundKind.CurrentRow)
        {
            if (_frame?.Unit == OqlWindowFrameUnit.Rows) { return position + (lower ? 0 : 1); }
            return lower ? _peerStart : _peerEnd;
        }

        if (_offsetRange)
        {
            if (IsNullish(key)) { return lower ? _peerStart : _peerEnd; }
            TryNumber(key, out decimal basis);
            BigInteger offset = DocumentSampleStatistics.Scaled(bound!.RangeOffset);
            var order = _order!;
            bool subtract = (kind == OqlWindowBoundKind.Preceding) != order.Descending;
            BigInteger target = DocumentSampleStatistics.Scaled(basis) + (subtract ? -offset : offset);
            ref int cursor = ref (lower ? ref _lowerCursor : ref _upperCursor);
            while (cursor < _count)
            {
                CountBoundaryWork();
                object? candidate = Key(cursor);
                int comparison;
                if (TryNumber(candidate, out decimal number))
                {
                    comparison = DocumentSampleStatistics.Scaled(number).CompareTo(target);
                    if (order.Descending) { comparison = -comparison; }
                }
                else
                {
                    // Every numeric target collates in the same type block as its basis.
                    comparison = DocumentExpressionEvaluator.CompareOrdered(candidate, key, order);
                }
                if (comparison > 0 || lower && comparison == 0) { break; }
                cursor++;
            }
            return cursor;
        }

        long distance = bound!.Offset;
        int current = _groupStarts is null ? position : _group;
        int limit = _groupStarts is null ? _count : _groups;
        int targetPosition;
        if (kind == OqlWindowBoundKind.Preceding)
        {
            if (distance > current) { return 0; }
            targetPosition = current - (int)distance;
        }
        else
        {
            if (distance >= limit - current) { return _count; }
            targetPosition = current + (int)distance;
        }
        if (!lower) { targetPosition++; }
        if (_groupStarts is null) { return targetPosition; }
        return targetPosition == _groups ? _count : _groupStarts[targetPosition];
    }

    private object? Key(int position) => _ordering[_indexes[_start + position]][0];

    private void CountBoundaryWork()
    {
        if (!_nested.SkipWindowCharge(DocumentWindowCharge.BoundaryMove)) { _nested.ConsumeWork(_cancellationToken); }
    }

    private static bool IsNullish(object? key) => key is null or DocumentMissing or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined };

    private static bool TryNumber(object? key, out decimal number)
    {
        switch (key)
        {
            case decimal value: number = value; return true;
            case long value: number = value; return true;
            case JsonElement { ValueKind: JsonValueKind.Number } value: number = value.GetDecimal(); return true;
            default: number = 0m; return false;
        }
    }

    private sealed class DebugView
    {
        public DebugView(DocumentWindowBoundaries value) { _ = value; }
    }
}
