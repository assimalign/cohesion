using System;
using System.Numerics;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    [System.Diagnostics.DebuggerDisplay("Positional window group")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
    private sealed class PositionGroup
    {
        private readonly SqlBoundOrdering[] _keys;
        private readonly object?[]? _range;
        private readonly PositionGroup _leader;
        private PositionGroup? _nextRange;

        internal PositionGroup(PositionWindow window, SqlWindowGroup plan, PositionGroup? previous)
        {
            Window = window;
            Plan = plan;
            var memory = window.Memory;
            memory.Reserve(48L + 8L * plan.KeyTypes.Length + 384L * plan.Functions.Count);
            _keys = plan.SortShared ? [] : [.. plan.Partition, .. plan.Ordering];
            _leader = plan.SortShared ? previous!._leader : this;
            Order = plan.SortShared ? previous!.Order : _keys.Length == 0 ? null
                : new SqlByteOrder(plan.KeyTypes, window.Count, memory.Reserve, memory.Release, window.Token);
            Functions = new PositionFunction[plan.Functions.Count];
            for (int i = 0; i < Functions.Length; i++)
            {
                var function = plan.Functions[i];
                Functions[i] = PositionFunction.Create(this, function);
                if (_range is null && function.Frame is { Syntax.Mode: SqlWindowFrameMode.Range } frame &&
                    (frame.StartOffset is not null || frame.EndOffset is not null))
                {
                    memory.Reserve(24L + 8L * window.Count);
                    _range = new object?[window.Count];
                    if (plan.SortShared)
                    {
                        _nextRange = _leader._nextRange;
                        _leader._nextRange = this;
                    }
                }
            }
        }

        internal PositionWindow Window { get; }
        internal SqlWindowGroup Plan { get; }
        internal SqlByteOrder? Order { get; }
        internal PositionFunction[] Functions { get; }
        internal int[] PeerStarts { get; private set; } = [];
        internal int PeerCount { get; private set; }
        internal int PeerNumber { get; private set; }

        internal object? RangeKey(int position) => _range![Window.Row(position)];

        internal bool Read(int row, object?[] source)
        {
            for (int k = 0; k < _keys.Length; k++)
            {
                var key = _keys[k];
                var value = Window.Evaluator.Evaluate(key.Key, source);
                if (!Order!.Append(k, value, key, Window.SortBudget)) { return false; }
                // A shorter shared ordering can have a RANGE offset on a key
                // which is just a partition or prefix component of this ordering.
                if (_range is not null && k == Plan.Partition.Count) { SaveRange(row, value); }
                for (var other = _nextRange; other is not null; other = other._nextRange)
                { if (k == other.Plan.Partition.Count) { other.SaveRange(row, value); } }
            }
            if (_keys.Length != 0) { Order!.Finish(row); }
            foreach (var function in Functions) { function.Read(row, source); }
            return true;
        }

        private void SaveRange(int row, object? value)
        {
            Window.Memory.Keep(value);
            _range![row] = value;
        }

        internal void Compute(byte[] starts, int[] peerStarts)
        {
            var token = Window.Token;
            foreach (var function in Functions) { function.Initialize(); }
            bool numbered = Plan.Functions.Exists(f => f.Frame?.Syntax.Mode == SqlWindowFrameMode.Groups);
            if (numbered) { PeerStarts = peerStarts; }
            for (int first = 0, end; first < Window.Count; first = end)
            {
                token.ThrowIfCancellationRequested();
                end = first + 1;
                if (numbered) { PeerCount = 1; peerStarts[0] = first; }
                while (end < Window.Count && (starts.Length == 0 || starts[end] != 2))
                {
                    token.ThrowIfCancellationRequested();
                    if (numbered && starts[end] != 0) { peerStarts[PeerCount++] = end; }
                    end++;
                }
                if (numbered) { peerStarts[PeerCount] = end; PeerNumber = 0; }
                foreach (var function in Functions) { function.Begin(first, end); }
                for (int peer = first, last; peer < end; peer = last)
                {
                    last = peer + 1;
                    while (last < end && (starts.Length == 0 || starts[last] == 0))
                    { token.ThrowIfCancellationRequested(); last++; }
                    for (int at = peer; at < last; at++)
                    {
                        token.ThrowIfCancellationRequested();
                        foreach (var function in Functions) { function.Step(at, peer, last); }
                    }
                    if (numbered) { PeerNumber++; }
                }
            }
            PeerStarts = [];
        }

        private sealed class DebugView
        {
            public DebugView(PositionGroup value) { _ = value; }
        }
    }

    // A column has a permanent address on an in-memory input. A file or a computed
    // expression needs its own vector. A filter guards evaluation of that expression.
    private readonly struct PositionArgument
    {
        private readonly SqlBoundExpression _expression;
        private readonly int _column;
        private readonly object?[]? _values;

        internal PositionArgument(PositionWindow window, SqlBoundExpression expression)
        {
            _expression = expression;
            _column = expression switch
            {
                SqlBoundColumn column => column.Ordinal,
                SqlBoundSlot slot => slot.Ordinal,
                _ => -1,
            };
            if (_column < 0 || !window.InMemory)
            {
                window.Memory.Reserve(24L + 8L * window.Count);
                _values = new object?[window.Count];
            }
        }

        internal void Read(PositionWindow window, int row, object?[] source, bool count)
        {
            if (_values is null) { return; }
            var value = count && _column >= 0 && source[_column] is SqlLargeValue
                ? SqlMovingWindowState.CountedRow : window.Evaluator.Evaluate(_expression, source);
            window.Memory.Keep(value);
            _values[row] = value;
        }

        internal object? At(PositionWindow window, int row, bool count)
        {
            if (_values is not null) { return _values[row]; }
            var value = window.Cell(row, _column);
            return count ? value : SqlLargeValue.Read(value);
        }
    }

    [System.Diagnostics.DebuggerDisplay("Positional window function")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
    private abstract class PositionFunction
    {
        private const int sharedCells = 1024;
        private readonly PositionArgument[] _arguments;
        private readonly bool[]? _filtered;
        private readonly bool _count;
        private object?[]? _objects;
        private long[]? _numbers;
        private byte[]? _nulls;
        private (long Number, object? Cell)[]? _cells;
        private int _head;
        private int _tail;

        protected PositionFunction(PositionGroup group, SqlWindowFunction plan)
        {
            Group = group;
            Plan = plan;
            Work = Window.Memory.Metrics.Analysis(plan);
            Ignore = plan.Expression.NullTreatment == SqlWindowNullTreatment.Ignore;
            _count = plan.Aggregate?.Function is SqlCountFunction;
            if (plan.Aggregate?.Filter is not null)
            {
                Window.Memory.Reserve(24L + PositionWindow.Align(Window.Count));
                _filtered = new bool[Window.Count];
            }
            Window.Memory.Reserve(24L + 24L * plan.Arguments.Count);
            _arguments = plan.Arguments.Count == 0 ? [] : new PositionArgument[plan.Arguments.Count];
            for (int i = 0; i < _arguments.Length; i++) { _arguments[i] = new(Window, plan.Arguments[i]); }
        }

        internal static PositionFunction Create(PositionGroup group, SqlWindowFunction plan) => plan.Name switch
        {
            "ROW_NUMBER" => new RowNumber(group, plan),
            "RANK" => new Rank(group, plan),
            "DENSE_RANK" => new DenseRank(group, plan),
            "NTILE" => new Buckets(group, plan),
            "PERCENT_RANK" => new PercentRank(group, plan),
            "CUME_DIST" => new Distribution(group, plan),
            "LAG" => new Lag(group, plan),
            "LEAD" => new Lead(group, plan),
            "FIRST_VALUE" => new FirstValue(group, plan),
            "LAST_VALUE" => new LastValue(group, plan),
            "NTH_VALUE" => new NthValue(group, plan),
            "COUNT" => new CountRows(group, plan),
            _ when plan.IntegerSum => new IntegerSum(group, plan),
            _ => new MovingAggregate(group, plan),
        };

        internal SqlWindowFunction Plan { get; }
        internal (object Start, object End) Offsets { get; set; }
        protected PositionGroup Group { get; }
        protected PositionWindow Window => Group.Window;
        protected SqlOperatorWork? Work { get; }
        protected CancellationToken Token => Window.Token;
        protected bool Ignore { get; }
        protected int Start { get; private set; }
        protected int End { get; private set; }

        internal void Read(int row, object?[] source)
        {
            if (_filtered is not null && !Window.Evaluator.Matches(Plan.Aggregate!.Filter, source))
            { _filtered[row] = true; return; }
            foreach (var argument in _arguments) { argument.Read(Window, row, source, _count); }
        }

        protected object? Argument(int position, int index = 0)
        {
            int row = Window.Row(position);
            if (_filtered?[row] == true) { return null; }
            return _arguments.Length == 0 ? SqlMovingWindowState.CountedRow : _arguments[index].At(Window, row, _count);
        }

        internal void Initialize()
        {
            int count = Window.Count;
            Window.Memory.Reserve(24L + 8L * count);
            // A navigation result can alias a different input row. Packing INT too
            // avoids a second per-reference box charge while both rows are live.
            if (Plan.Type == DatabaseType.Int64 || Plan.IntegerSum || this is Navigation && Plan.Type == DatabaseType.Int32)
            {
                int bytes = (int)((count + 7L) / 8);
                Window.Memory.Reserve(24L + PositionWindow.Align(bytes));
                _numbers = new long[count];
                _nulls = new byte[bytes];
                // A row number over all rows never repeats. Other results do, for example the
                // count of a partition, and the rows that hold one number share its object.
                if (count >= 64 && !(this is RowNumber && Group.Plan.Partition.Count == 0))
                {
                    int cells = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Min(count, 4 * sharedCells)) / 4;
                    Window.Memory.Reserve(24L + 16L * cells);
                    _cells = new (long, object?)[cells];
                }
            }
            else { _objects = new object?[count]; }
        }

        internal object? Result(int row)
        {
            if (_objects is not null) { return _objects[row]; }
            if ((_nulls![row >> 3] & (1 << (row & 7))) != 0) { return null; }
            long number = _numbers![row];
            if (_cells is null) { return Cell(number); }
            ref var shared = ref _cells[number & (_cells.Length - 1)];
            if (shared.Cell is null || shared.Number != number) { shared = (number, Cell(number)); }
            return shared.Cell;
        }

        // SQL SUM of integers returns NUMERIC even when its coefficient fits in Int64.
        private object Cell(long number)
        {
            if (Plan.IntegerSum) { return (decimal)number; }
            return Plan.Type == DatabaseType.Int32 ? (object)(int)number : number;
        }

        protected void Number(int row, long value) => _numbers![row] = value;

        protected void Save(int row, object? value)
        {
            if (_objects is null)
            {
                if (value is null) { _nulls![row >> 3] |= (byte)(1 << (row & 7)); }
                else { Number(row, value is int i ? i : (long)value); }
                return;
            }
            Window.Memory.Keep(value);
            _objects[row] = value;
        }

        internal void Begin(int start, int end)
        {
            _head = _tail = Start = start;
            End = end;
            BeginPartition();
        }

        protected virtual void BeginPartition() { }

        internal void Step(int at, int peer, int last)
        {
            int first = Start, end = last;
            if (Plan.Frame is { } frame)
            {
                first = Bound(frame.Syntax.Start, Offsets.Start, false, at, peer, last);
                end = Bound(frame.Syntax.End, Offsets.End, true, at, peer, last);
            }
            Write(Window.Row(at), at, peer, last, Members(Plan, first, end, at, peer, last));
        }

        protected abstract void Write(int row, int at, int peer, int last, WindowMembers members);

        private int Bound(SqlWindowFrameBound bound, object offset, bool ending, int at, int peer, int last)
        {
            var mode = Plan.Frame!.Syntax.Mode;
            if (bound.Kind == SqlWindowFrameBoundKind.UnboundedPreceding) { return Start; }
            if (bound.Kind == SqlWindowFrameBoundKind.UnboundedFollowing) { return End; }
            if (bound.Kind == SqlWindowFrameBoundKind.CurrentRow)
            { return mode == SqlWindowFrameMode.Rows ? at + (ending ? 1 : 0) : ending ? last : peer; }
            bool preceding = bound.Kind == SqlWindowFrameBoundKind.Preceding;
            if (mode == SqlWindowFrameMode.Range)
            {
                var order = Group.Plan.Ordering[0];
                var basis = Group.RangeKey(at);
                ref int cursor = ref (ending ? ref _tail : ref _head);
                while (cursor < End)
                {
                    Token.ThrowIfCancellationRequested();
                    if (Work is not null) { Work.WindowBoundaryVisits++; }
                    var value = Group.RangeKey(cursor);
                    bool included = basis is null ? ending ? cursor < last : cursor >= peer
                        : value is null ? ending ? order.NullsFirst : !order.NullsFirst
                        : SqlWindowRange.InRange(value, basis, offset, preceding != order.IsDescending, ending != order.IsDescending);
                    if (ending != included) { break; }
                    cursor++;
                }
                return cursor;
            }
            decimal target = (mode == SqlWindowFrameMode.Groups ? Group.PeerNumber : at) +
                (preceding ? -(decimal)(long)offset : (long)offset) + (ending ? 1 : 0);
            return mode == SqlWindowFrameMode.Groups ? Group.PeerStarts[(int)Math.Clamp(target, 0, Group.PeerCount)]
                : (int)Math.Clamp(target, Start, End);
        }

        private sealed class DebugView
        {
            public DebugView(PositionFunction value) { _ = value; }
        }
    }

    private sealed class RowNumber : PositionFunction
    {
        internal RowNumber(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Write(int row, int at, int peer, int last, WindowMembers members) => Number(row, at - Start + 1);
    }

    private sealed class Rank : PositionFunction
    {
        internal Rank(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Write(int row, int at, int peer, int last, WindowMembers members) => Number(row, peer - Start + 1);
    }

    private sealed class DenseRank : PositionFunction
    {
        private long _rank;
        internal DenseRank(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void BeginPartition() => _rank = 0;
        protected override void Write(int row, int at, int peer, int last, WindowMembers members)
        {
            if (peer == at) { _rank++; }
            Number(row, _rank);
        }
    }

    private sealed class PercentRank : PositionFunction
    {
        internal PercentRank(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Write(int row, int at, int peer, int last, WindowMembers members)
            => Save(row, End - Start == 1 ? 0d : (double)(peer - Start) / (End - Start - 1));
    }

    private sealed class Distribution : PositionFunction
    {
        internal Distribution(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Write(int row, int at, int peer, int last, WindowMembers members)
            => Save(row, (double)(last - Start) / (End - Start));
    }

    private sealed class Buckets : PositionFunction
    {
        private long? _buckets;
        internal Buckets(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void BeginPartition()
        {
            _buckets = Argument(Start) is { } value ? WindowInteger(value, Plan) : null;
            if (_buckets <= 0) { throw new SqlExecutionException("CS05078", ErrorMessages.WindowBucketCount, location: Plan.Expression.Location); }
        }
        protected override void Write(int row, int at, int peer, int last, WindowMembers members)
            => Save(row, _buckets is { } count ? Tile(at - Start, End - Start, count) : null);
    }

    private abstract class Navigation : PositionFunction
    {
        protected Navigation(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }

        protected void Navigate(int row, int at, int direction)
        {
            long offset = 1;
            if (Plan.Arguments.Count > 1)
            {
                if (Argument(at, 1) is not { } value) { Save(row, null); return; }
                offset = WindowInteger(value, Plan);
            }
            if (Ignore && offset != 0)
            {
                if (offset < 0) { direction = -direction; }
                decimal remaining = Math.Abs((decimal)offset);
                for (int next = at + direction; next >= Start && next < End; next += direction)
                {
                    Token.ThrowIfCancellationRequested();
                    var candidate = Argument(next);
                    if (candidate is not null && --remaining == 0)
                    { Save(row, NormalizeGroupValue(candidate, Plan.Type)); return; }
                }
            }
            else
            {
                decimal target = at + direction * (decimal)offset;
                if (target >= Start && target < End)
                { Save(row, NormalizeGroupValue(Argument((int)target), Plan.Type)); return; }
            }
            Save(row, Plan.Arguments.Count > 2 ? NormalizeGroupValue(Argument(at, 2), Plan.Type) : null);
        }
    }

    private sealed class Lag : Navigation
    {
        internal Lag(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Write(int row, int at, int peer, int last, WindowMembers members) => Navigate(row, at, -1);
    }

    private sealed class Lead : Navigation
    {
        internal Lead(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Write(int row, int at, int peer, int last, WindowMembers members) => Navigate(row, at, 1);
    }

    private abstract class FrameValue : PositionFunction
    {
        protected FrameValue(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }

        protected void Select(int row, WindowMembers members, long nth, bool reverse)
        {
            for (int segment = reverse ? 2 : 0; reverse ? segment >= 0 : segment < 3; segment += reverse ? -1 : 1)
            {
                var (first, last) = members.Range(segment);
                if (!Ignore)
                {
                    if (nth > last - first) { nth -= last - first; continue; }
                    int target = reverse ? last - (int)nth : first + (int)nth - 1;
                    Save(row, NormalizeGroupValue(Argument(target), Plan.Type));
                    return;
                }
                for (int at = reverse ? last - 1 : first; reverse ? at >= first : at < last; at += reverse ? -1 : 1)
                {
                    Token.ThrowIfCancellationRequested();
                    if (Argument(at) is { } candidate && --nth == 0)
                    { Save(row, NormalizeGroupValue(candidate, Plan.Type)); return; }
                }
            }
            Save(row, null);
        }
    }

    private sealed class FirstValue : FrameValue
    {
        internal FirstValue(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Write(int row, int at, int peer, int last, WindowMembers members) => Select(row, members, 1, false);
    }

    private sealed class LastValue : FrameValue
    {
        internal LastValue(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Write(int row, int at, int peer, int last, WindowMembers members) => Select(row, members, 1, true);
    }

    private sealed class NthValue : FrameValue
    {
        internal NthValue(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Write(int row, int at, int peer, int last, WindowMembers members)
        {
            if (Argument(at, 1) is not { } value) { Save(row, null); return; }
            long nth = WindowInteger(value, Plan);
            if (nth <= 0) { throw new SqlExecutionException("CS05082", ErrorMessages.WindowNthPositive, location: Plan.Expression.Location); }
            Select(row, members, nth, false);
        }
    }
}
