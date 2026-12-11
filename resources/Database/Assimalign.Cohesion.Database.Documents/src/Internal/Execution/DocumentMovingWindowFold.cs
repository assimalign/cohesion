using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// Reversible native transitions over the disjoint, advancing intervals of one partition.
/// </summary>
[DebuggerDisplay("DocumentMovingWindowFold")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class DocumentMovingWindowFold
{
    private static readonly BigInteger _maximumCoefficient = (BigInteger.One << 96) - 1;
    private readonly string _name;
    private readonly bool _star;
    private readonly bool _extremum;
    private readonly bool _boolean;
    private readonly int _partitionSize;
    private readonly DocumentNestedExecutionContext _nested;
    private readonly CancellationToken _cancellationToken;
    private readonly Func<int, ValueTask<object?>> _read;
    private readonly DocumentAggregateMemory.Reservation _state;
    private readonly DocumentAggregateMemory.Reservation _scratch;
    private readonly byte[] _flags;
    private readonly decimal[] _numbers;
    private readonly Interval[] _intervals;
    private readonly DocumentSampleStatistics? _statistics;
    private readonly long[] _scales;
    private BigInteger _sum;
    private BigInteger _absoluteSum;
    private byte _scale;
    private long _count;
    private long _trueCount;
    private bool _restart;

    internal DocumentMovingWindowFold(string name, bool star, int count, int slots, DocumentNestedExecutionContext nested,
        DocumentAggregateMemory.Reservation state, DocumentAggregateMemory.Reservation scratch,
        Func<int, ValueTask<object?>> read, CancellationToken cancellationToken)
    {
        _name = name;
        _star = star;
        _nested = nested;
        _state = state;
        _scratch = scratch;
        _read = read;
        _cancellationToken = cancellationToken;
        _partitionSize = count;
        _extremum = name is "MIN" or "MAX";
        _boolean = name is "BOOL_AND" or "BOOL_OR" or "EVERY";
        // Includes interval handles, decimal scale counts and bounded exact sums/moments.
        if (!nested.SkipWindowCharge(DocumentWindowCharge.MovingState)) { state.Charge(1024L + slots * 96L); }
        _scales = name is "SUM" or "AVG" or "RATIO_TO_REPORT" ? new long[29] : [];
        _statistics = name is "STDDEV" or "VARIANCE" ? new DocumentSampleStatistics() : null;

        // Two bits distinguish unread, ignored, admitted and true. COUNT(*) has no input to store.
        int flagBytes = _extremum || star ? 0 : (int)((count + 3L) / 4);
        bool numeric = _scales.Length != 0 || _statistics is not null;
        if (flagBytes != 0 && !nested.SkipWindowCharge(DocumentWindowCharge.MovingInputs))
        { state.Charge(32L + flagBytes + (numeric ? 32L + count * (long)sizeof(decimal) : 0)); }
        _flags = flagBytes == 0 ? [] : new byte[flagBytes];
        _numbers = numeric ? new decimal[count] : [];
        _intervals = new Interval[slots];
        for (int i = 0; i < slots; i++) { _intervals[i] = new Interval(); }
    }

    internal async ValueTask<(bool Applied, object? Value)> TryMoveAsync(DocumentWindowIntervals frame)
    {
        if (_restart) { return (false, null); }
        // Drop all expired contributions before checking a new sum. A member can
        // move between exclusion intervals without ever belonging to the frame twice.
        for (int slot = 0; slot < _intervals.Length; slot++)
        {
            var state = _intervals[slot];
            var (first, _) = frame[slot];
            for (int position = state.First; position < Math.Min(first, state.End); position++)
            {
                Work(DocumentWindowCharge.InverseTransition);
                if (_extremum)
                {
                    if (state.Length > 0 && state.Front.Position == position) { state.RemoveFront(_state); }
                }
                else { Change(state, position, -1, _star ? Input.Admitted : Flags(position)); }
            }
            state.First = first;
        }
        for (int slot = 0; slot < _intervals.Length; slot++)
        {
            var state = _intervals[slot];
            var (first, end) = frame[slot];
            for (int position = Math.Max(first, state.End); position < end; position++)
            {
                await AddAsync(state, position).ConfigureAwait(false);
                if (_restart) { return (false, null); }
            }
            state.End = end;
        }
        if (_extremum)
        {
            object? extreme = null;
            foreach (var interval in _intervals)
            {
                if (interval.Length == 0) { continue; }
                object? candidate = interval.Front.Value;
                if (extreme is null || Better(candidate, extreme)) { extreme = candidate; }
            }
            return (true, extreme);
        }
        if (_name == "COUNT") { return (true, _count); }
        if (_count == 0) { return (true, null); }
        if (_statistics is not null) { return (true, _statistics.Finish(_name == "STDDEV")); }
        if (_scales.Length != 0) { return SumResult(); }
        return (true, _name == "BOOL_OR" ? _trueCount != 0 : _trueCount == _count);
    }

    private async ValueTask AddAsync(Interval interval, int position)
    {
        if (_extremum)
        {
            // A dominated candidate leaves the deque immediately. If this input later
            // enters another exclusion interval, evaluate its deterministic argument there.
            try
            {
                object? value = await _read(position).ConfigureAwait(false);
                Work(DocumentWindowCharge.Transition);
                if (value is null or DocumentMissing) { return; }
                while (interval.Length > 0 && Better(value, interval.Back.Value)) { interval.RemoveBack(_state); }
                interval.EnsureCapacity(_partitionSize, _state, _nested);
                long bytes = _nested.SkipWindowCharge(DocumentWindowCharge.MovingInputs) ? 0 : _scratch.Detach();
                _state.Adopt(bytes);
                interval.Append(position, value, bytes);
            }
            finally { _scratch.Rewind(0); }
            return;
        }

        Input input = _flags.Length == 0 ? Input.Unread : Flags(position);
        if (input == Input.Unread)
        {
            if (_star) { Work(DocumentWindowCharge.FrameVisit); input = Input.Admitted; }
            else
            {
                try { input = Remember(await _read(position).ConfigureAwait(false), position); }
                finally { _scratch.Rewind(0); }
            }
            if (_flags.Length != 0) { _flags[position >> 2] |= (byte)((int)input << ((position & 3) * 2)); }
        }
        Work(DocumentWindowCharge.Transition);
        Change(interval, position, 1, input);
    }

    private Input Flags(int position) => (Input)((_flags[position >> 2] >> ((position & 3) * 2)) & 3);

    private Input Remember(object? value, int position)
    {
        if (value is null or DocumentMissing) { return Input.Ignored; }
        if (_boolean) { return value is bool boolean ? (boolean ? Input.True : Input.Admitted) : Input.Ignored; }
        if (_numbers.Length != 0)
        {
            if (value is not (decimal or long) && (_statistics is not null || _name == "RATIO_TO_REPORT")) { return Input.Ignored; }
            _numbers[position] = DocumentExpressionEvaluator.Number(value);
        }
        return Input.Admitted;
    }

    private (bool Applied, object? Value) SumResult()
    {
        BigInteger coefficient = BigInteger.Abs(_sum) / DocumentSampleStatistics.ScaleFactor(_scale);
        bool negative = _sum.Sign < 0;
        if (_sum.IsZero)
        {
            if (_scales[_scale] != _count)
            {
                _restart = true;
                return (false, null);
            }
            // With equal scales decimal cancellation retains the sign of the left addend.
            // The last nonzero input cancels that addend exactly. If their scales differ,
            // ordered replay also preserves the sign chosen by decimal's scale alignment.
            for (int i = _intervals.Length - 1; i >= 0; i--)
            {
                var interval = _intervals[i];
                if (interval.LastNonzero < interval.First) { continue; }
                decimal last = _numbers[interval.LastNonzero];
                negative = !decimal.IsNegative(last);
                break;
            }
        }
        decimal sum = new(unchecked((int)(uint)(coefficient & uint.MaxValue)),
            unchecked((int)(uint)((coefficient >> 32) & uint.MaxValue)),
            unchecked((int)(uint)(coefficient >> 64)), negative, _scale);
        return (true, _name == "AVG" ? sum / _count : sum);
    }

    private void Change(Interval state, int position, int direction, Input input)
    {
        if (input == Input.Ignored) { return; }
        if (input == Input.True) { _trueCount += direction; }
        if (_statistics is not null)
        {
            _statistics.Change(_numbers[position], direction);
        }
        else if (_scales.Length != 0)
        {
            decimal number = _numbers[position];
            BigInteger scaled = DocumentSampleStatistics.Scaled(number);
            _sum += direction * scaled;
            _absoluteSum += direction * BigInteger.Abs(scaled);
            _scales[number.Scale] += direction;
            if (direction > 0)
            {
                if (number != 0m) { state.LastNonzero = position; }
                _scale = Math.Max(_scale, number.Scale);
                // At the largest active scale the sum of magnitudes bounds *every*
                // sequential partial sum. When it does not fit, replay before reading
                // another expression so rounding, overflow and failure order are preserved.
                _restart = number == 0m && decimal.IsNegative(number) ||
                    _absoluteSum > _maximumCoefficient * DocumentSampleStatistics.ScaleFactor(_scale);
            }
            else
            {
                while (_scale > 0 && _scales[_scale] == 0) { _scale--; }
            }
        }
        _count += direction;
    }

    private bool Better(object? candidate, object? current)
    {
        Work(DocumentWindowCharge.QueueComparison);
        int order = DocumentExpressionEvaluator.Compare(candidate, current, _cancellationToken);
        return _name == "MIN" ? order < 0 : order > 0;
    }

    private void Work(DocumentWindowCharge charge)
    {
        if (!_nested.SkipWindowCharge(charge)) { _nested.ConsumeWork(_cancellationToken); }
    }

    private enum Input : byte
    {
        Unread,
        Ignored,
        Admitted,
        True,
    }

    [DebuggerDisplay("Interval")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private sealed class Interval
    {
        private (int Position, object? Value, long Bytes)[] _queue = [];
        private long _queueBytes;
        private int _head;
        internal int First;
        internal int End;
        internal int LastNonzero = -1;
        internal int Length { get; private set; }
        internal (int Position, object? Value, long Bytes) Front => _queue[_head];
        internal (int Position, object? Value, long Bytes) Back => _queue[Index(Length - 1)];

        internal void EnsureCapacity(int limit, DocumentAggregateMemory.Reservation state, DocumentNestedExecutionContext nested)
        {
            if (Length < _queue.Length) { return; }
            int capacity = (int)Math.Min(limit, Math.Max(4L, _queue.Length * 2L));
            long bytes = nested.SkipWindowCharge(DocumentWindowCharge.MovingQueue) ? 0 : 32L + capacity * 24L;
            state.Charge(bytes);
            var queue = new (int Position, object? Value, long Bytes)[capacity];
            int first = Math.Min(Length, _queue.Length - _head);
            Array.Copy(_queue, _head, queue, 0, first);
            Array.Copy(_queue, 0, queue, first, Length - first);
            _queue = queue;
            _head = 0;
            state.Rewind(state.Bytes - _queueBytes);
            _queueBytes = bytes;
        }

        internal void Append(int position, object value, long bytes)
        {
            _queue[Index(Length)] = (position, value, bytes);
            Length++;
        }

        internal void RemoveFront(DocumentAggregateMemory.Reservation state)
        {
            int at = _head;
            _head = Index(1);
            Remove(at, state);
        }

        internal void RemoveBack(DocumentAggregateMemory.Reservation state) => Remove(Index(Length - 1), state);

        private void Remove(int index, DocumentAggregateMemory.Reservation state)
        {
            long bytes = _queue[index].Bytes;
            _queue[index] = default;
            state.Rewind(state.Bytes - bytes);
            Length--;
        }

        private int Index(int offset) => offset >= _queue.Length - _head ? offset - (_queue.Length - _head) : _head + offset;

        private sealed class DebugView
        {
            public DebugView(Interval value) { _ = value; }
        }
    }

    private sealed class DebugView
    {
        public DebugView(DocumentMovingWindowFold value) { _ = value; }
    }
}
