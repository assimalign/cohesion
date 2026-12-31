using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private static long WindowFixedBytes(SqlWindowAggregatePlan plan)
        => 128L + 96L * (plan.InputWidth + plan.Projections.Count) + 64L * plan.OrderBy.Count;

    private SqlWindowMemory.Stage WindowMemory(SqlWindowAggregatePlan plan, SqlStatementMetrics metrics, SqlDatabaseSession? owner)
    {
        if (!_catalog.ForceRowWindowsForTest && CanRestartWindow(plan) && CanRestartWindowOutput(plan) &&
            plan.Groups.TrueForAll(group => group.Partition.TrueForAll(key => key.Collation.IsFixed) &&
                group.Ordering.TrueForAll(key => key.Collation.IsFixed) && group.Functions.TrueForAll(function =>
                    function.Aggregate is not { } aggregate || SqlStandardLibrary.IgnoresWindowOrdering(aggregate.Function))))
        {
            return new SqlWindowMemory.Positional(metrics, _definitions.StatementMemoryBudget, WindowFixedBytes(plan))
                { ReadsInputBack = owner is null, PassScanRows = plan.Input is SqlSelectPlan };
        }
        return new SqlWindowMemory.Stage(metrics, _definitions.StatementMemoryBudget) { ReadsInputBack = owner is null };
    }

    private DatabaseResult? TryPositionalWindow(SqlWindowAggregatePlan plan, DatabaseResultSet input,
        SqlWindowMemory.Positional memory, int width, SqlExpressionEvaluator evaluator, SqlDatabaseSession? owner,
        Dictionary<SqlWindowFrameBinding, (object Start, object End)> offsets, CancellationToken token)
    {
        long count = input is SqlWindowInputSpool file ? file.Count : ((SqlMaterializedResultSet)input).Rows.Count;
        if (count > Array.MaxLength - 1) { return null; }
        var metrics = memory.Metrics;
        long visits = metrics.WindowFrameWorkVisits;
        int peak = metrics.PeakOrderedRows;
        WindowCounter[]? counters = null;
        try
        {
            if (metrics.IsAnalyzing)
            {
                int length = width - plan.InputWidth + 2 * plan.Groups.Count;
                memory.Reserve(24L + 40L * length);
                counters = new WindowCounter[length];
                int index = 0;
                foreach (var group in plan.Groups)
                {
                    counters[index++] = new(metrics.Analysis(group)!);
                    counters[index++] = new(metrics.Analysis(group.Functions)!);
                    foreach (var function in group.Functions) { counters[index++] = new(metrics.Analysis(function)!); }
                }
            }
            var window = new PositionWindow(this, plan, input, (int)count, memory, evaluator, token);
            if (window.Compute(offsets))
            {
                bool drain = owner is not null && plan.OrderBy.Count == 0 && !plan.IsDistinct;
                memory.Reserve(24L + 8L * width + 32L * (width - plan.InputWidth));
                // The second reader must still fit alongside the completed result
                // vectors. Refuse here, while the original input is still intact.
                if (input is SqlWindowInputSpool spool)
                {
                    memory.Reserve(spool.ReadBytes);
                    memory.Release(spool.ReadBytes);
                }
                memory.RunsOnce = drain;
                memory.ProjectingResult = true;
                memory.ExpectOutput(plan.Projections);
                var result = MaterializeSelect(window.Output(width, drain), plan.Projections, plan.OrderBy,
                    plan.Limit, plan.Offset, plan.IsDistinct, evaluator, plan.OrderByProjections, token,
                    spillOwner: drain ? owner : null);
                _catalog.ObserveWindowForTest?.Invoke("positions");
                return result;
            }
        }
        catch (SqlExecutionException error) when (memory.ProjectingResult
            ? !memory.RunsOnce && SqlWindowInputSpool.IsMemoryRefusal(error)
            : error.Diagnostics[0].Code is not (StorageTempException.DamageCode or StorageTempException.UnavailableCode or
                StorageTempException.RecordTooLargeCode or StorageTempException.StatementQuotaCode or
                StorageTempException.EngineQuotaCode or StorageTempException.FreeSpaceCode))
        { }
        catch (SqlEvaluationException) when (!memory.ProjectingResult) { }
        catch (OverflowException) when (!memory.ProjectingResult) { }

        memory.CancelOutput();
        metrics.PeakOrderedRows = peak;
        metrics.RestoreWindowFrameWorkVisits(visits);
        if (counters is not null) { foreach (var saved in counters) { saved.Restore(); } }
        _catalog.ObserveWindowForTest?.Invoke("retry");
        return null;
    }

    private readonly record struct WindowCounter(SqlOperatorWork Work, long Candidates, long Added, long Removed, long Boundaries)
    {
        internal WindowCounter(SqlOperatorWork work) : this(work, work.Candidates, work.WindowTransitions,
            work.WindowInverseTransitions, work.WindowBoundaryVisits) { }

        internal void Restore()
        {
            Work.Candidates = Candidates;
            Work.WindowTransitions = Added;
            Work.WindowInverseTransitions = Removed;
            Work.WindowBoundaryVisits = Boundaries;
        }
    }

    [System.Diagnostics.DebuggerDisplay("Positional window")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
    private sealed class PositionWindow
    {
        private readonly SqlPlanExecutor _executor;
        private readonly SqlWindowAggregatePlan _plan;
        private readonly DatabaseResultSet _input;
        private readonly PositionGroup[] _groups;
        private int[] _order = [];
        private byte[] _starts = [];

        internal PositionWindow(SqlPlanExecutor executor, SqlWindowAggregatePlan plan, DatabaseResultSet input,
            int count, SqlWindowMemory.Positional memory, SqlExpressionEvaluator evaluator, CancellationToken token)
        {
            _executor = executor;
            _plan = plan;
            _input = input;
            Count = count;
            Memory = memory;
            Evaluator = evaluator;
            Token = token;
            memory.Reserve(24L + 256L * plan.Groups.Count);
            _groups = new PositionGroup[plan.Groups.Count];
        }

        internal int Count { get; }
        internal SqlWindowMemory.Positional Memory { get; }
        internal long SortBudget => Memory.SortBudget / _groups.Length;
        internal SqlExpressionEvaluator Evaluator { get; }
        internal CancellationToken Token { get; }
        internal bool InMemory => _input is SqlMaterializedResultSet;
        internal object? Cell(int row, int column) => ((SqlMaterializedResultSet)_input).Rows[row][column];
        internal int Row(int at) => _order.Length == 0 ? at : _order[at];

        private void Phase(string phase)
        {
            _executor._catalog.ObserveWindowForTest?.Invoke(phase);
            Token.ThrowIfCancellationRequested();
        }

        private IEnumerable<object?[]> Input()
        {
            if (_input is SqlWindowInputSpool spool)
            {
                Phase("read");
                return spool.Read(Token, keepRun: true);
            }
            return ((SqlMaterializedResultSet)_input).Rows;
        }

        internal bool Compute(Dictionary<SqlWindowFrameBinding, (object Start, object End)> offsets)
        {
            PositionGroup? previous = null;
            bool groups = false;
            for (int i = 0; i < _groups.Length; i++)
            {
                var plan = _plan.Groups[i];
                var group = _groups[i] = new PositionGroup(this, plan, previous);
                previous = group;
                if (Count == 0) { continue; }
                foreach (var function in group.Functions)
                {
                    if (function.Plan.Frame is not { } frame) { continue; }
                    groups |= frame.Syntax.Mode == SqlWindowFrameMode.Groups;
                    if (!offsets.TryGetValue(frame, out var pair))
                    {
                        Memory.Reserve(256);
                        pair = (Offset(frame.StartOffset, frame.Syntax.Mode), Offset(frame.EndOffset, frame.Syntax.Mode));
                        offsets.Add(frame, pair);
                    }
                    function.Offsets = pair;
                }
            }
            Phase("keys");
            int ordinal = 0;
            foreach (var row in Input())
            {
                Token.ThrowIfCancellationRequested();
                if (row.Length != _plan.InputWidth || ordinal >= Count) { throw Damaged(); }
                foreach (var group in _groups) { if (!group.Read(ordinal, row)) { return false; } }
                ordinal++;
            }
            if (ordinal != Count) { throw Damaged(); }
            foreach (var group in _groups) { group.Order?.DropReferences(); }

            if (_groups[0].Order is not null)
            {
                Memory.Reserve(48L + Align(4L * Count) + Align(Count));
                _order = new int[Count];
                _starts = new byte[Count];
            }
            int[] peerStarts = [];
            if (groups)
            {
                Memory.Reserve(24L + Align(4L * (Count + 1)));
                peerStarts = new int[Count + 1];
            }
            for (int i = 0; i < _groups.Length; i++)
            {
                var group = _groups[i];
                var plan = group.Plan;
                if (Memory.Metrics.Analysis(plan) is { } work) { work.Candidates += Count; }
                if (!plan.SortShared)
                {
                    Phase("sort");
                    group.Order?.Sort();
                    if (Memory.Metrics.Analysis(plan.Functions) is { } sort) { sort.Candidates++; }
                }
                if (group.Order is { } order)
                {
                    MarkStarts(plan, order);
                    if (i + 1 == _groups.Length || !_groups[i + 1].Plan.SortShared) { order.Release(); }
                }
                Phase("functions");
                group.Compute(_starts, peerStarts);
            }
            _order = [];
            _starts = [];
            Memory.Release((groups ? 24L + Align(4L * (Count + 1)) : 0) +
                (_groups[0].Order is null ? 0 : 48L + Align(4L * Count) + Align(Count)));
            return true;
        }

        private object Offset(SqlBoundExpression? expression, SqlWindowFrameMode mode)
            => expression is null ? 0 : ValidateWindowOffset(Evaluator.Evaluate(expression, []), mode);

        private static SqlExecutionException Damaged() => new(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged);
        internal static long Align(long bytes) => (bytes + 7) & ~7L;

        private void MarkStarts(SqlWindowGroup group, SqlByteOrder order)
        {
            int partition = order.Prefix(group.Partition.Count);
            int peer = order.Prefix(group.KeyTypes.Length);
            int first = 0, partitionLength = 0, peerLength = 0;
            for (int at = 0; at < Count; at++)
            {
                Token.ThrowIfCancellationRequested();
                bool split = at == 0 || partition != 0 && !order.Same(at, partition, ref partitionLength);
                if (split) { peerLength = 0; }
                bool next = split || partition != peer && !order.Same(at, peer, ref peerLength);
                _starts[at] = split ? (byte)2 : next ? (byte)1 : (byte)0;
                if (next && group.OrderPeersByOrdinal)
                {
                    if (at > first + 1) { order.SortOrdinals(first, at); }
                    first = at;
                }
            }
            if (group.OrderPeersByOrdinal && Count > first + 1) { order.SortOrdinals(first, Count); }
            for (int at = 0; at < Count; at++)
            {
                Token.ThrowIfCancellationRequested();
                _order[at] = order.Row(at);
            }
        }

        internal IEnumerable<object?[]> Output(int width, bool drain)
        {
            Phase("output");
            var combined = new object?[width];
            // Only this collector's private list can be consumed. Views and shared
            // relation caches can still have readers elsewhere in the statement.
            var owned = drain && _input is SqlMaterializedResultSet set && ReferenceEquals(set.Rows, Memory.OwnedRows)
                ? set : null;
            using var reader = owned is null ? Input().GetEnumerator() : null;
            for (int row = 0; row < Count; row++)
            {
                Token.ThrowIfCancellationRequested();
                var source = owned is not null ? owned.Rows[row] : reader!.MoveNext() ? reader.Current : throw Damaged();
                source.CopyTo(combined, 0);
                foreach (var group in _groups)
                {
                    foreach (var function in group.Functions) { combined[function.Plan.Ordinal] = function.Result(row); }
                }
                try { yield return combined; }
                finally
                {
                    // LIMIT may dispose the iterator at the yield.
                    if (owned is not null)
                    {
                        Array.Clear(combined);
                        owned.ClearRow(row);
                        Memory.DropRow(source, ownedInput: true);
                    }
                }
            }
            if (owned is not null) { owned.ClearRows(); Memory.ReleaseList(); }
        }

        private sealed class DebugView
        {
            public DebugView(PositionWindow value) { _ = value; }
        }
    }
}
