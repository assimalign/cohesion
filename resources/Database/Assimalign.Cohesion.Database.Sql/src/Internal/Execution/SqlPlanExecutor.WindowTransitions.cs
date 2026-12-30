using System;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Each exclusion interval has two forward cursors. Only ANALYZE needs to
    // distinguish an input's first visit from its entry into a second interval.
    private abstract class PositionAggregate : PositionFunction
    {
        private readonly (int First, int Last)[] _cursors;
        private readonly bool[]? _visited;
        private WindowMembers _previous;

        protected PositionAggregate(PositionGroup group, SqlWindowFunction plan) : base(group, plan)
        {
            int segments = plan.Frame?.Syntax.Exclusion is null or SqlWindowExclusion.NoOthers ? 1 : 3;
            Window.Memory.Reserve(24L + 8L * segments);
            _cursors = new (int, int)[segments];
            if (Work is not null && segments > 1)
            {
                Window.Memory.Reserve(24L + PositionWindow.Align(Window.Count));
                _visited = new bool[Window.Count];
            }
        }

        protected override void BeginPartition()
        {
            Array.Fill(_cursors, (Start, Start));
            Reset();
        }

        protected sealed override void Write(int row, int at, int peer, int last, WindowMembers members)
        {
            if (at == Start || members != _previous)
            {
                for (int segment = 0; segment < _cursors.Length; segment++)
                {
                    ref var cursor = ref _cursors[segment];
                    var (first, end) = members.Range(segment);
                    while (cursor.First < Math.Min(first, cursor.Last))
                    {
                        Token.ThrowIfCancellationRequested();
                        if (Work is not null) { Work.WindowInverseTransitions++; }
                        Change(segment, cursor.First++, -1);
                    }
                    if (cursor.Last < first) { cursor.Last = first; }
                    while (cursor.Last < end)
                    {
                        Token.ThrowIfCancellationRequested();
                        if (Work is not null)
                        {
                            if (_visited is null || !_visited[cursor.Last]) { Work.Candidates++; }
                            if (_visited is not null) { _visited[cursor.Last] = true; }
                            Work.WindowTransitions++;
                        }
                        Change(segment, cursor.Last++, 1);
                    }
                    cursor.First = first;
                }
                _previous = members;
                Finish();
            }
            Emit(row);
        }

        protected abstract void Reset();
        protected abstract void Change(int segment, int position, int direction);
        protected virtual void Finish() { }
        protected abstract void Emit(int row);
    }

    private sealed class CountRows : PositionAggregate
    {
        private long _count;
        internal CountRows(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Reset() => _count = 0;
        protected override void Change(int segment, int position, int direction)
        {
            if (Argument(position) is not null) { _count += direction; }
        }
        protected override void Emit(int row) => Number(row, _count);
    }

    private sealed class IntegerSum : PositionAggregate
    {
        private long _sum;
        private long _count;
        internal IntegerSum(PositionGroup group, SqlWindowFunction plan) : base(group, plan) { }
        protected override void Reset() => _sum = _count = 0;
        protected override void Change(int segment, int position, int direction)
        {
            if (Argument(position) is not { } value) { return; }
            long number = value switch
            {
                int i => i,
                short s => s,
                sbyte b => b,
                _ => throw new OverflowException(),
            };
            _sum = checked(_sum + direction * number);
            _count += direction;
        }
        protected override void Emit(int row)
        {
            if (_count == 0) { Save(row, null); }
            else { Number(row, _sum); }
        }
    }

    private sealed class MovingAggregate : PositionAggregate
    {
        private readonly SqlMovingWindowState[] _states;
        private readonly object?[]? _values;
        private object? _result;

        internal MovingAggregate(PositionGroup group, SqlWindowFunction plan) : base(group, plan)
        {
            int segments = plan.Frame?.Syntax.Exclusion is null or SqlWindowExclusion.NoOthers ? 1 : 3;
            var aggregate = plan.Aggregate!;
            var memory = Window.Memory;
            memory.Reserve(24L + 8L * segments);
            _states = new SqlMovingWindowState[segments];
            if (aggregate.Function is SqlExtremumFunction)
            {
                memory.Reserve(24L + 8L * Window.Count);
                _values = new object?[Window.Count];
            }
            var collation = aggregate.Collation.Resolve(Window.Evaluator.SubqueryValues);
            for (int i = 0; i < segments; i++)
            {
                _states[i] = new SqlMovingWindowState(plan.Name, collation, _values ?? [], memory.Reserve,
                    aggregate.Function is SqlStatisticsFunction && plan.Type is DatabaseType.Float32 or DatabaseType.Float64);
            }
        }

        protected override void Reset()
        {
            foreach (var state in _states) { state.Reset(); }
        }

        protected override void Change(int segment, int position, int direction)
        {
            var state = _states[segment];
            if (_values is null) { state.ChangeValue(Argument(position), direction); }
            else if (direction < 0) { state.Remove(position); }
            else
            {
                if (_values[position] is null && Argument(position) is { } value)
                {
                    Window.Memory.Keep(value);
                    _values[position] = value;
                }
                state.Add(position, Token);
            }
        }

        protected override void Finish() => _result = NormalizeGroupValue(SqlMovingWindowState.Result(_states), Plan.Type);
        protected override void Emit(int row) => Save(row, _result);
    }
}
