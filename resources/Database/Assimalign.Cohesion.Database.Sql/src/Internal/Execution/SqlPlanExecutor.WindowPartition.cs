using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // The fitting path already owns the permutation. Keep its single reference in
    // the evaluator's closure; only a refused partition constructs the disk state.
    [DebuggerDisplay("Window partition order")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private readonly struct WindowPartitionOrder
    {
        private readonly object _order;

        internal WindowPartitionOrder(int[] indexes) => _order = indexes;
        internal WindowPartitionOrder(SpilledWindowPartition disk) => _order = disk;
        internal static WindowPartitionOrder Empty => new(Array.Empty<int>());
        internal int[] Indexes => (int[])_order;
        internal SpilledWindowPartition? Disk => _order as SpilledWindowPartition;

        private sealed class DebugView
        {
            public DebugView(WindowPartitionOrder order) { _ = order; }
        }
    }

    [DebuggerDisplay("Spilled window partition")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private sealed class SpilledWindowPartition : IDisposable
    {
        private readonly SqlWindowPartitionSpool _partition;
        private readonly SqlWindowInputSpool _output;
        private readonly Collation[] _collations;
        private readonly int _keyCount;
        private readonly object?[] _cachedResults;
        private readonly int _rowStart;
        private readonly CancellationToken _token;
        private readonly (int Group, int Row)[] _bounds;
        private readonly SpilledMovingFrame?[] _moving;
        private int _group;
        private int _peerFirst;
        private int _current = -1;
        private object?[] _currentRecord = [];
        private object?[] _currentRow = [];
        private int _last = -1;
        private object?[] _lastRecord = [];
        private object?[]? _lastRow;

        internal SpilledWindowPartition(SqlWindowPartitionSpool partition, SqlWindowInputSpool output,
            Collation[] collations, SqlWindowGroup group, CancellationToken token)
        {
            _partition = partition;
            _output = output;
            _collations = collations;
            _rowStart = 1 + collations.Length;
            _keyCount = group.Partition.Count + group.Ordering.Count;
            _token = token;
            _lastRecord = partition.Read(0);
            _last = 0;
            // The two decoded records reserved by the spool also lend their cells to
            // the row slices. Charge the slice arrays and an overlapping peer anchor
            // or extremum while a third value is read.
            AdditionalScratch = 48L + 16L * (_lastRecord.Length - _rowStart);
            if (group.Functions.Exists(function => function.Frame?.Syntax.Mode == SqlWindowFrameMode.Groups ||
                function.Name is "MIN" or "MAX"))
            { AdditionalScratch += partition.MaximumDecodedBytes; }
            _cachedResults = new object?[group.Functions.Count];
            _bounds = new (int, int)[2 * group.Functions.Count];
            _moving = new SpilledMovingFrame[group.Functions.Count];
        }

        internal long AdditionalScratch { get; }
        internal SqlWindowInputSpool Output => _output;

        internal object?[] ReadRow(int position)
        {
            if (position == _current) { return _currentRow; }
            ReadRecord(position);
            return _lastRow ??= _lastRecord[_rowStart..];
        }

        private object?[] ReadRecord(int position)
        {
            if (position == _current) { return _currentRecord; }
            if (position != _last)
            {
                _lastRow = null;
                _lastRecord = [];
                _lastRecord = _partition.Read(position);
                _last = position;
            }
            return _lastRecord;
        }

        internal object? ReadKey(int position, int column) => ReadRecord(position)[1 + column];

        internal object?[] BeginRow(int position)
        {
            var row = ReadRow(position);
            _currentRecord = ReadRecord(position);
            _currentRow = row;
            _current = position;
            return row;
        }

        internal void RetainCachedResult(int index, object? value, SqlWindowMemory memory)
        {
            if (ReferenceEquals(_cachedResults[index], value)) { return; }
            if (_cachedResults[index] is { } previous) { memory.ReleaseValue(previous); }
            _cachedResults[index] = value;
            if (value is not null) { memory.RetainValue(value); }
        }

        internal void Emit(object?[] row, SqlWindowGroup group)
        {
            row.CopyTo(_currentRecord, _rowStart);
            _output.Append(_currentRecord, _token);
            SqlRowCollector.ObserveBuffer?.Invoke("window-partition-row", _currentRecord);
            // A neighboring read can still see the decoded input. The ring owns
            // only its original cells, never this pass's computed output values.
            foreach (var function in group.Functions) { _currentRecord[_rowStart + function.Ordinal] = null; }
            _current = _last = -1;
            _currentRecord = _currentRow = _lastRecord = [];
            _lastRow = null;
        }

        // A GROUPS head/tail never moves backwards. Each cursor visits each peer
        // boundary at most once, including a following offset beyond the last group.
        internal int GroupBound(int index, bool ending, int peerFirst, long offset, bool preceding)
        {
            if (_peerFirst != peerFirst) { _peerFirst = peerFirst; _group++; }
            decimal target = _group + (preceding ? -(decimal)offset : offset) + (ending ? 1 : 0);
            ref var cursor = ref _bounds[2 * index + (ending ? 1 : 0)];
            while (cursor.Group < target && cursor.Row < _partition.Count)
            {
                var anchor = ReadRecord(cursor.Row);
                do { cursor.Row++; }
                while (cursor.Row < _partition.Count && SamePeer(anchor, ReadRecord(cursor.Row)));
                cursor.Group++;
            }
            return cursor.Row;
        }

        internal int PeerEnd(int peerStart)
        {
            var anchor = ReadRecord(peerStart);
            int at = peerStart + 1;
            while (at < _partition.Count && SamePeer(anchor, ReadRecord(at))) { at++; }
            return at;
        }

        private bool SamePeer(object?[] left, object?[] right)
        {
            for (int column = 0; column < _keyCount; column++)
            {
                var a = left[1 + column];
                var b = right[1 + column];
                if (a is null ? b is not null : b is null || SqlValueComparer.Compare(a, b, _collations[column]) != 0)
                { return false; }
            }
            return true;
        }

        internal Task<object?> MovingFrameAsync(SqlPlanExecutor executor, SqlWindowFunction function, int index,
            WindowMembers members, SqlExpressionEvaluator evaluator, SqlStatementContext statement, Action<long> reserve)
        {
            var moving = _moving[index] ??= new SpilledMovingFrame(this, function, executor, evaluator, statement, reserve);
            return moving.ApplyAsync(members);
        }

        public void Dispose()
        {
            foreach (var moving in _moving) { moving?.Dispose(); }
        }

        [DebuggerDisplay("Spilled moving window frame")]
        [DebuggerTypeProxy(typeof(DebugView))]
        private sealed class SpilledMovingFrame : IDisposable
        {
            private readonly SpilledWindowPartition _disk;
            private readonly SqlGroupAggregate _aggregate;
            private readonly SqlWindowFunction _function;
            private readonly SqlPlanExecutor _executor;
            private readonly SqlExpressionEvaluator _evaluator;
            private readonly SqlStatementContext _statement;
            private readonly SqlOperatorWork? _work;
            private readonly Collation _collation;
            private readonly SqlMovingWindowState[] _states;
            private readonly int? _inputOrdinal;
            private readonly SqlWindowPartitionMap? _arguments;
            private readonly SqlWindowPartitionMap? _queue;
            private readonly (int First, int Last, (int Tag, int Row)[]? Slots)[] _extrema;

            internal SpilledMovingFrame(SpilledWindowPartition disk, SqlWindowFunction function, SqlPlanExecutor executor,
                SqlExpressionEvaluator evaluator, SqlStatementContext statement, Action<long> reserve)
            {
                _disk = disk;
                _function = function;
                _aggregate = function.Aggregate!;
                _executor = executor;
                _evaluator = evaluator;
                _statement = statement;
                _work = statement.Metrics.Analysis(function);
                _collation = _aggregate.Collation.Resolve(executor._subqueryValues);
                int segments = function.Frame?.Syntax.Exclusion is null or SqlWindowExclusion.NoOthers ? 1 : 3;
                _states = new SqlMovingWindowState[segments];
                for (int i = 0; i < segments; i++)
                {
                    _states[i] = new SqlMovingWindowState(function.Name, _collation, [], reserve,
                        _aggregate.Function is SqlStatisticsFunction && function.Type is DatabaseType.Float32 or DatabaseType.Float64);
                }
                // Plain column values and COUNT(*) already have a stable address in
                // the partition. Computed arguments, filters, and the distinct visit
                // counter need the evaluated bit as well as the nullable value.
                if (_aggregate.Filter is null && _aggregate.Arguments.Length > 0)
                {
                    _inputOrdinal = _aggregate.Arguments[0] switch
                    {
                        SqlBoundColumn column => column.Ordinal,
                        SqlBoundSlot slot => slot.Ordinal,
                        _ => null,
                    };
                }
                bool directlyAddressable = _inputOrdinal.HasValue || _aggregate.Filter is null && _aggregate.Arguments.Length == 0;
                bool cacheArguments = !directlyAddressable || _work is not null && segments > 1;
                if (function.Name is "MIN" or "MAX")
                {
                    _extrema = new (int, int, (int, int)[]?)[segments];
                    _queue = new SqlWindowPartitionMap(disk._partition);
                }
                else { _extrema = []; }
                try
                {
                    if (cacheArguments)
                    { _arguments = new SqlWindowPartitionMap(disk._partition); }
                }
                finally { if (cacheArguments && _arguments is null) { _queue?.Dispose(); } }
            }

            internal async Task<object?> ApplyAsync(WindowMembers members)
            {
                object? extreme = null;
                for (int segment = 0; segment < _states.Length; segment++)
                {
                    var state = _states[segment];
                    var (first, last) = members.Range(segment);
                    while (state.First < Math.Min(first, state.Last))
                    {
                        _disk._token.ThrowIfCancellationRequested();
                        if (_work is not null) { _work.WindowInverseTransitions++; }
                        if (_queue is null) { state.ChangeValue(await ArgumentAsync(state.First).ConfigureAwait(false), -1); }
                        else if (_extrema[segment].First < _extrema[segment].Last && QueueAt(segment, _extrema[segment].First) == state.First)
                        { _extrema[segment].First++; }
                        state.First++;
                    }
                    if (state.Last < first) { state.First = state.Last = first; }
                    while (state.Last < last)
                    {
                        _disk._token.ThrowIfCancellationRequested();
                        int at = state.Last++;
                        var value = await ArgumentAsync(at, entering: true).ConfigureAwait(false);
                        if (_work is not null) { _work.WindowTransitions++; }
                        if (_queue is null) { state.ChangeValue(value, 1); }
                        else if (value is not null)
                        {
                            while (_extrema[segment].Last > _extrema[segment].First)
                            {
                                int tail = QueueAt(segment, _extrema[segment].Last - 1);
                                if (!Better(value, (await ArgumentAsync(tail).ConfigureAwait(false))!)) { break; }
                                _extrema[segment].Last--;
                            }
                            Enqueue(segment, at);
                        }
                    }
                    state.First = first;
                    if (_queue is not null && _extrema[segment].First < _extrema[segment].Last)
                    {
                        var candidate = (await ArgumentAsync(QueueAt(segment, _extrema[segment].First)).ConfigureAwait(false))!;
                        if (extreme is null || Better(candidate, extreme)) { extreme = candidate; }
                    }
                }
                return NormalizeGroupValue(_queue is null ? SqlMovingWindowState.Result(_states) : extreme, _function.Type);
            }

            private bool Better(object left, object right)
                => Math.Sign(SqlValueComparer.Compare(left, right, _collation)) == (_function.Name == "MAX" ? 1 : -1);

            private long QueueKey(int segment, int slot) => (long)slot * _states.Length + segment;

            private int QueueAt(int segment, int slot)
            {
                if (_extrema[segment].Slots is { } slots)
                {
                    var entry = slots[slot & (slots.Length - 1)];
                    if (entry.Tag == slot + 1) { return entry.Row; }
                }
                if (_queue!.TryGet(QueueKey(segment, slot), out var cell) && cell is int position) { return position; }
                throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged);
            }

            // Keep positions at the two ends of a small live deque in a ring.
            // Evict a slot to disk only if it still belongs to the current frame.
            // A tag distinguishes a slot overwritten after popping the tail.
            private void Enqueue(int segment, int position)
            {
                ref var deque = ref _extrema[segment];
                int slot = deque.Last;
                var slots = deque.Slots;
                int capacity = slots?.Length ?? 0;
                if ((capacity == 0 || slot - deque.First == capacity) && capacity < 2048)
                {
                    int next = Math.Max(16, capacity * 2);
                    if (_disk._partition.TryReserveDequeMemory(24L + 8L * next))
                    {
                        slots = new (int Tag, int Row)[next];
                        if (deque.Slots is { } previous)
                        {
                            foreach (var entry in previous)
                            {
                                if (entry.Tag > deque.First && entry.Tag <= slot)
                                { slots[(entry.Tag - 1) & (next - 1)] = entry; }
                            }
                            _disk._partition.ReleaseMapMemory(24L + 8L * capacity);
                        }
                        deque.Slots = slots;
                    }
                }
                if (slots is null) { _queue!.Set(QueueKey(segment, slot), position); }
                else
                {
                    ref var entry = ref slots[slot & (slots.Length - 1)];
                    if (entry.Tag > deque.First && entry.Tag <= slot)
                    { _queue!.Set(QueueKey(segment, entry.Tag - 1), entry.Row); }
                    entry = (slot + 1, position);
                }
                deque.Last++;
            }

            private async ValueTask<object?> ArgumentAsync(int at, bool entering = false)
            {
                if (_arguments?.TryGet(at, out var cached) == true) { return cached; }
                if (_work is not null && entering) { _work.Candidates++; }
                object? value = null;
                if (_inputOrdinal is { } column) { value = _disk.ReadRecord(at)[_disk._rowStart + column]; }
                else if (_aggregate.Filter is null && _aggregate.Arguments.Length == 0) { value = SqlMovingWindowState.CountedRow; }
                else
                {
                    var row = _disk.ReadRow(at);
                    await _executor.PrepareSubqueriesAsync(_aggregate.Filter, row, _statement, _disk._token).ConfigureAwait(false);
                    if (_evaluator.Matches(_aggregate.Filter, row))
                    {
                        foreach (var argument in _aggregate.Arguments)
                        { await _executor.PrepareSubqueriesAsync(argument, row, _statement, _disk._token).ConfigureAwait(false); }
                        value = _aggregate.Arguments.Length == 0 || IsCountedLargeValue(_aggregate, row)
                            ? SqlMovingWindowState.CountedRow : _evaluator.Evaluate(_aggregate.Arguments[0], row);
                    }
                }
                _arguments?.Set(at, value);
                return value;
            }

            public void Dispose()
            {
                try { _arguments?.Dispose(); }
                finally
                {
                    foreach (ref var deque in _extrema.AsSpan())
                    {
                        if (deque.Slots is { } slots)
                        {
                            deque.Slots = null;
                            _disk._partition.ReleaseMapMemory(24L + 8L * slots.Length);
                        }
                    }
                    _queue?.Dispose();
                }
            }

            private sealed class DebugView
            {
                public DebugView(SpilledMovingFrame frame) { _ = frame; }
            }
        }

        private sealed class DebugView
        {
            public DebugView(SpilledWindowPartition partition) { _ = partition; }
        }
    }
}
