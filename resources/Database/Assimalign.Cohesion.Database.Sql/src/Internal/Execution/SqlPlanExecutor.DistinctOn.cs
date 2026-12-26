using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    internal static Func<string, SqlStatementMetrics, bool>? SkipDistinctOnReservation { get; set; }

    private async Task<DatabaseResult> ExecuteDistinctOnAsync(SqlDistinctOnPlan plan, SqlStatementContext statement,
        CancellationToken token, SqlDatabaseSession? spillOwner = null)
    {
        var evaluator = ExecutionEvaluator(_subqueryValues, token);
        using var filter = new DistinctOnFilter(plan, statement.Metrics, _definitions.StatementMemoryBudget, evaluator);
        if (filter.IsComplete) { return MaterializeProjected(plan.Projections, []); }

        var ordered = TryReadDistinctOnIndex(plan, statement, evaluator, token);
        if (ordered is not null) { return Collect(ordered); }

        // The child owns WHERE, grouping, windows and sorting. A retired index falls
        // back to its original ORDER BY through ExecuteOrderedSelect. Its page/run
        // cursor and the output collector share the statement's single memory grant.
        DatabaseResultSet input;
        // The sorted stage and final output may overlap on disk. Both must draw
        // from the same statement quota, including when the outer result spills.
        statement.Metrics.BeginStageResult();
        try { input = (DatabaseResultSet)await ExecuteAsync(plan.Input, statement, token).ConfigureAwait(false); }
        finally { statement.Metrics.EndStageResult(); }
        DatabaseResult? result = null;
        try
        {
            result = Collect(input switch
            {
                SqlMaterializedResultSet materialized => ConsumeDistinctOnInput(materialized, token),
                SqlSpilledResultSet spilled => spilled.ReadValues(statement.Metrics, _definitions.StatementMemoryBudget, token, rawValues: true),
                SqlWindowInputSpool staged => staged.Read(token),
                _ => throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.QuerySourceRequired),
            });
            return result;
        }
        catch (Exception failure) when (input is SqlSpilledResultSet spilled)
        {
            spilled.DisposeAfterFailure(failure);
            throw;
        }
        finally
        {
            try { await input.DisposeAsync().ConfigureAwait(false); }
            catch (Exception failure) when (result is SqlSpilledResultSet undelivered)
            {
                undelivered.DisposeAfterFailure(failure);
                throw;
            }
        }

        DatabaseResult Collect(IEnumerable<object?[]> sorted)
        {
            using var outputs = new SqlRowCollector([], _subqueryValues, null, null, token, statement.Metrics, SelectBufferBudget);
            foreach (var row in sorted)
            {
                token.ThrowIfCancellationRequested();
                if (!filter.Take(row)) { continue; }
                outputs.Add(row[..plan.Projections.Count], [], spillOwner);
                if (filter.IsComplete) { break; }
            }
            return FinishCollected(outputs, plan.Projections, null, null, false, evaluator, token);
        }
    }

    private IEnumerable<object?[]>? TryReadDistinctOnIndex(SqlDistinctOnPlan plan, SqlStatementContext statement,
        SqlExpressionEvaluator evaluator, CancellationToken token)
    {
        if (plan.Input is not SqlSelectPlan { Access: SqlOrderedIndexPath path } scan
            || !TryResolveSeekTree(scan.Table, path.Index, out var tree)) { return null; }
        return Read();

        IEnumerable<object?[]> Read()
        {
            statement.Metrics.AccessPath = "ordered:" + path.Index.Name + (path.Reverse ? ":backward" : ":forward");
            long start = statement.Metrics.RecordsExamined;
            try
            {
                foreach (var (_, source) in SeekRows(scan.Table, path, tree, statement, token))
                {
                    if (!evaluator.Matches(scan.Where, source)) { continue; }
                    var output = ProjectRow(source, scan.Projections, evaluator, token);
                    // Index-order proof admits only pass-through source or output columns.
                    for (int i = 0; i < plan.KeySlots.Count; i++)
                    {
                        output[plan.KeySlots[i]] = scan.OrderBy[i].Key is SqlBoundSlot slot
                            ? output[slot.Ordinal - scan.Table.Columns.Count]
                            : SqlLargeValue.Read(source[((SqlBoundColumn)scan.OrderBy[i].Key).Ordinal]);
                    }
                    yield return output;
                }
            }
            finally
            {
                if (statement.Metrics.Analysis(scan) is { } work)
                { work.Candidates += statement.Metrics.RecordsExamined - start; }
            }
        }
    }

    private async IAsyncEnumerable<object?[]> ReadRecursiveDistinctOnAsync(SqlDistinctOnPlan plan, SqlSubqueryValues? frame,
        SqlStatementContext statement, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        cancellationToken.ThrowIfCancellationRequested();
        ContainsLike |= plan.ContainsLike;
        var evaluator = ExecutionEvaluator(frame, cancellationToken);
        using var filter = new DistinctOnFilter(plan, statement.Metrics, _definitions.StatementMemoryBudget, evaluator);
        if (filter.IsComplete) { yield break; }
        if (TryReadDistinctOnIndex(plan, statement, evaluator, cancellationToken) is { } ordered)
        {
            foreach (var row in ordered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!filter.Take(row)) { continue; }
                yield return row[..plan.Projections.Count];
                if (filter.IsComplete) { yield break; }
            }
            yield break;
        }
        await foreach (var row in ReadRecursiveQueryAsync(plan.Input, frame, statement, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!filter.Take(row)) { continue; }
            yield return row[..plan.Projections.Count];
            if (filter.IsComplete) { yield break; }
        }
    }

    private IEnumerable<object?[]> ConsumeDistinctOnInput(SqlMaterializedResultSet input, CancellationToken token)
    {
        SqlSelectMemory memory = default;
        var window = SqlWindowMemory.For(_metrics);
        try
        {
            // The materialized child has returned its local grant. Adopt its list and
            // unconsumed rows, or drain rows already retained by an enclosing window.
            long slots = input.RowBufferBytes;
            _metrics!.ReservePlainSelectMemory(slots, _definitions.StatementMemoryBudget);
            memory.Bytes = slots;
            if (window is null)
            {
                foreach (var row in input.Rows)
                {
                    token.ThrowIfCancellationRequested();
                    ReserveSelectRow(ref memory, row, overhead: 0);
                }
            }
            for (int i = 0; i < input.Rows.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = input.Rows[i];
                input.ClearRow(i);
                if (window is null)
                {
                    long released = memory.RemoveRow(row, overhead: 0);
                    _metrics.ReleasePlainSelectMemory(released);
                    memory.Bytes -= released;
                }
                else { window.ReleaseRow(row); }
                yield return row;
            }
        }
        finally
        {
            if (window is not null)
            {
                foreach (var row in input.Rows) { window.ReleaseRow(row); }
            }
            input.ClearRows();
            ReleaseSelectMemory(ref memory);
        }
    }

    // The sort fixes deferred collations at the last qualifying row. A later rejected
    // row may clear its subquery frame before the first-of-group filter starts.
    private static ConditionalWeakTable<SqlStatementMetrics, DistinctOnFilter>? _deferredDistinctOn;

    internal static void CaptureDistinctOnCollations(SqlStatementMetrics? metrics, SqlDistinctOnOrdering ordering, Collation[] collations)
    {
        if (metrics is null || _deferredDistinctOn?.TryGetValue(metrics, out var filter) != true) { return; }
        for (int i = 0; i < ordering.KeyCount; i++)
        {
            if (!ordering[i].Collation.IsFixed)
            {
                filter!.Capture(collations);
                return;
            }
        }
    }

    [System.Diagnostics.DebuggerDisplay("SQL first row per ordered group")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DistinctOnFilter.DebugView))]
    private sealed class DistinctOnFilter : IDisposable
    {
        private readonly SqlDistinctOnPlan _plan;
        private readonly SqlStatementMetrics _metrics;
        private readonly SqlOperatorWork? _work;
        private readonly long _budget;
        private readonly SqlSubqueryValues? _subqueries;
        private DistinctOnFilter? _parent;
        private bool _deferred;
        private Collation[]? _collations;
        private object?[]? _previous;
        private long _workspace;
        private long _keyBytes;
        private long _skip;
        private long _remaining;

        internal DistinctOnFilter(SqlDistinctOnPlan plan, SqlStatementMetrics metrics, long budget,
            SqlExpressionEvaluator evaluator)
        {
            _plan = plan;
            _metrics = metrics;
            _budget = budget;
            _subqueries = evaluator.SubqueryValues;
            _work = metrics.Analysis(plan);
            _remaining = plan.Limit?.Initialize(evaluator).Count ?? long.MaxValue;
            _skip = plan.Offset?.Initialize(evaluator).Count ?? 0;
            if (_remaining == 0) { return; }
            foreach (int slot in plan.KeySlots)
            {
                if (plan.Input.OutputProjections[slot].Collation.IsFixed) { continue; }
                // Only a deferred grouping key needs to receive the sort's snapshot.
                // A nested invocation restores its caller when its reader unwinds.
                try
                {
                    AllocateWorkspace();
                    var filters = LazyInitializer.EnsureInitialized(ref _deferredDistinctOn);
                    filters.TryGetValue(metrics, out _parent);
                    filters.AddOrUpdate(metrics, this);
                    _deferred = true;
                }
                catch { Dispose(); throw; }
                break;
            }
        }

        private void AllocateWorkspace()
        {
            long bytes = 128L + 8L * _plan.KeySlots.Count;
            _metrics.ReservePlainSelectMemory(bytes, _budget);
            _workspace = bytes;
            _collations = new Collation[_plan.KeySlots.Count];
        }

        internal void Capture(Collation[] collations) => Array.Copy(collations, _collations!, _plan.KeySlots.Count);

        internal bool IsComplete => _remaining == 0;

        internal bool Take(object?[] row)
        {
            if (_work is not null) { _work.Candidates++; }
            var slots = _plan.KeySlots;
            if (_previous is null)
            {
                // The previous key array and its payload are admitted separately below.
                if (_collations is null)
                {
                    AllocateWorkspace();
                    for (int i = 0; i < slots.Count; i++)
                    { _collations![i] = _plan.Input.OutputProjections[slots[i]].Collation.Resolve(_subqueries); }
                }
            }
            else
            {
                int i = 0;
                while (i < slots.Count && GroupKeyComparer.EqualCell(_previous[i], row[slots[i]], _collations![i])) { i++; }
                if (i == slots.Count) { return false; }
                _previous = null;
                _metrics.ReleasePlainSelectMemory(_keyBytes);
                _keyBytes = 0;
            }

            var key = new object?[slots.Count];
            for (int i = 0; i < slots.Count; i++) { key[i] = row[slots[i]]; }
            if (SkipDistinctOnReservation?.Invoke("previous-key", _metrics) != true)
            {
                long bytes = SqlSelectMemory.VectorBytes(key);
                _metrics.ReservePlainSelectMemory(bytes, _budget);
                _keyBytes = bytes;
            }
            _previous = key;
            SkipDistinctOnReservation?.Invoke("previous-key.admitted", _metrics);
            if (_work is not null) { _work.DistinctOnGroups++; }
            if (_skip > 0) { _skip--; return false; }
            _remaining--;
            return true;
        }

        public void Dispose()
        {
            if (_deferred)
            {
                if (_parent is null) { _deferredDistinctOn!.Remove(_metrics); }
                else { _deferredDistinctOn!.AddOrUpdate(_metrics, _parent); }
                _deferred = false;
                _parent = null;
            }
            _previous = null;
            _collations = null;
            _metrics.ReleasePlainSelectMemory(_workspace + _keyBytes);
            _keyBytes = 0;
            _workspace = 0;
        }

        private sealed class DebugView { public DebugView(DistinctOnFilter value) { } }
    }
}
