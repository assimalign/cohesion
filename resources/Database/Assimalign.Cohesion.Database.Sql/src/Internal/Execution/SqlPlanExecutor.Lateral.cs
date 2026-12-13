using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Negative controls for each ownership handoff, scoped by the tests to one statement.
    internal static Func<string, SqlStatementMetrics, bool>? SkipLateralReservation { get; set; }

    private static bool HasLateralLoop(SqlJoinPlan plan)
    {
        for (int index = 0; index < plan.Steps.Count; index++)
        { if (plan.Steps[index] is SqlLateralLoopStep) { return true; } }
        return false;
    }

    private IAsyncEnumerable<object?[]> EnumerateJoinTreeRowsAsync(SqlJoinPlan plan,
        SqlStatementContext statement, Func<int, IEnumerable<object?[]>> readInput,
        CancellationToken cancellationToken, int? dmlTarget, SqlJoinRowMode mode)
        => HasStreamingFunction(plan) ? ReadFunctionJoinAsync(plan, statement, readInput, cancellationToken)
            : HasLateralLoop(plan)
            ? ReadLateralJoinAsync(plan, _subqueryValues, statement, readInput, cancellationToken)
            : EnumerateNormalizedJoinRowsAsync(plan, statement, readInput, cancellationToken, dmlTarget, mode);

    private async IAsyncEnumerable<object?[]> ReadLateralJoinAsync(SqlJoinPlan plan, SqlSubqueryValues? parent,
        SqlStatementContext statement, Func<int, IEnumerable<object?[]>> readInput,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var cache = parent?.MemoryMetrics is null ? CreateLateralCache(parent, statement) : null;
        var evaluator = ExecutionEvaluator(parent, token);
        statement.Metrics.JoinAccessPaths = plan.Steps.Select(step => step is SqlLateralLoopStep ? "lateral-loop" :
            step.Hash is null ? "join-scan" : "join-hash").ToArray();
        using var output = new LateralRows(this, "joined");
        await Fill(plan.Tree!, null, output).ConfigureAwait(false);
        foreach (var row in output.Rows) { token.ThrowIfCancellationRequested(); yield return row; }

        async ValueTask Fill(SqlJoinTree node, object?[]? prefix, LateralRows destination)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            token.ThrowIfCancellationRequested();
            if (node.Step is not { } step)
            {
                var binding = plan.Bindings[node.Binding];
                if (binding.Source.Derived is SqlLateralRelation lateral)
                {
                    using var inner = new LateralRows(this, "inner");
                    await ReadLateralBodyAsync(lateral, prefix!, cache?.Values ?? parent, statement, inner, token).ConfigureAwait(false);
                    foreach (var row in inner.Rows) { AddInput(row); }
                }
                else
                {
                    foreach (var row in readInput(node.Binding)) { AddInput(row); }
                }
                return;

                void AddInput(object?[] input)
                {
                    token.ThrowIfCancellationRequested();
                    var joined = prefix is null ? new object?[(plan as SqlLockJoinPlan)?.Width ?? plan.Columns.Count] : (object?[])prefix.Clone();
                    if (plan is SqlLockJoinPlan locking) { locking.CopyInput(input, node.Binding, joined); }
                    else { input.CopyTo(joined, binding.Offset); }
                    destination.Add(joined);
                }
            }

            using var left = new LateralRows(this, "joined");
            await Fill(node.Left!, prefix, left).ConfigureAwait(false);
            if (left.Rows.Count == 0 && step.Kind != SqlJoinType.FullOuter) { return; }

            bool dependent = step is SqlLateralLoopStep;
            using var fixedRight = dependent ? null : new LateralRows(this, "joined");
            using var hash = step.Hash is { } keys ? new SqlHashJoinTable(keys, statement.Metrics,
                _definitions.StatementMemoryBudget, trackUnmatched: step.Kind == SqlJoinType.FullOuter, evaluator: evaluator) : null;
            if (fixedRight is not null)
            {
                await Fill(node.Right!, prefix, fixedRight).ConfigureAwait(false);
                if (hash is not null)
                {
                    foreach (var row in fixedRight.Rows) { hash.Add(row, token); }
                    fixedRight.Clear();
                }
            }
            int rightStart = plan.Columns.Count, rightEnd = 0;
            if (!dependent)
            {
                // Written subtrees occupy contiguous column slots even after RIGHT swaps its children.
                foreach (int index in node.Right!.Leaves())
                {
                    var input = plan.Bindings[index];
                    rightStart = Math.Min(rightStart, input.Offset);
                    rightEnd = Math.Max(rightEnd, input.Offset + input.Source.Columns.Count);
                }
            }
            foreach (var outer in left.Rows)
            {
                token.ThrowIfCancellationRequested();
                using var perRow = dependent ? new LateralRows(this, "joined") : null;
                if (perRow is not null) { await Fill(node.Right!, outer, perRow).ConfigureAwait(false); }
                bool matched = false;
                if (hash is not null)
                {
                    foreach (int entry in hash.ProbeEntries(outer, token))
                    {
                        if (await Match(hash.RowAt(entry)).ConfigureAwait(false))
                        {
                            matched = true;
                            if (step.Kind == SqlJoinType.FullOuter) { hash.MarkMatched(entry); }
                        }
                    }
                }
                else
                {
                    foreach (var row in (perRow ?? fixedRight!).Rows)
                    { if (await Match(row).ConfigureAwait(false)) { matched = true; } }
                }
                if (!matched && step.Kind is SqlJoinType.LeftOuter or SqlJoinType.RightOuter or SqlJoinType.FullOuter)
                { destination.Add(outer); }

                async ValueTask<bool> Match(object?[] right)
                {
                    token.ThrowIfCancellationRequested();
                    statement.Metrics.RecordJoinCandidate();
                    if (statement.Metrics.Analysis(step) is { } work) { work.Candidates++; }
                    var joined = right;
                    if (!dependent)
                    {
                        joined = (object?[])outer.Clone();
                        Array.Copy(right, rightStart, joined, rightStart, rightEnd - rightStart);
                        (plan as SqlLockJoinPlan)?.MergeMarks(joined, right);
                    }
                    await PrepareSubqueriesAsync(step.Condition, joined, statement, token).ConfigureAwait(false);
                    if (!evaluator.Matches(step.Condition, joined)) { return false; }
                    destination.Add(joined);
                    return true;
                }
            }
            if (step.Kind == SqlJoinType.FullOuter)
            { foreach (var row in hash!.Unmatched(token)) { destination.Add(row); } }
        }
    }

    private async ValueTask ReadLateralBodyAsync(SqlLateralRelation relation, object?[] outer,
        SqlSubqueryValues? parent, SqlStatementContext statement, LateralRows rows, CancellationToken token)
    {
        var previous = _subqueryValues;
        SqlSubqueryValues? parameters = null;
        long frameBytes = 0, resultBytes = 0;
        var metrics = statement.Metrics;
        metrics.BeginInternalResult();
        try
        {
            // The left input owns the row and its payload. This charge covers the two
            // lexical frames, their initial slot arrays and empty value stores.
            if (SkipLateralReservation?.Invoke("frame", metrics) != true)
            {
                metrics.ReservePlainSelectMemory(1024, _definitions.StatementMemoryBudget);
                frameBytes = 1024;
            }
            SkipLateralReservation?.Invoke("frame.admitted", metrics);
            parameters = SqlSubqueryValues.WithMemory(parent, relation.ScopeId, [], false, metrics, _definitions.StatementMemoryBudget);
            parameters.BeginRow(outer);
            _subqueryValues = new SqlSubqueryValues(parameters);
            var work = metrics.Analysis(relation);
            if (work is not null) { work.LateralExecutions++; }
            using var analysis = metrics.EnterRelationAnalysis(relation);
            await using var result = (DatabaseResultSet)await ExecuteRootAsync(relation.Query, statement, token,
                statement.Session).ConfigureAwait(false);
            if (SkipLateralReservation?.Invoke("body-result", metrics) != true)
            {
                resultBytes = result switch
                {
                    SqlMaterializedResultSet body => body.ReserveMemory(metrics, _definitions.StatementMemoryBudget, token, plainSelect: true),
                    SqlSpilledResultSet spilled => spilled.ReserveReader(metrics, _definitions.StatementMemoryBudget, converting: true),
                    _ => 0,
                };
            }
            SkipLateralReservation?.Invoke("body-result.admitted", metrics);
            await foreach (var row in result.GetRowsAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var values = new object?[row.FieldCount];
                for (int index = 0; index < values.Length; index++)
                { values[index] = SqlBinaryValue.CopyShared(SqlMaterializedRow.ReadValue(row, index, result.Columns[index].Type)); }
                rows.Add(values);
                if (work is not null) { work.Candidates++; }
            }
        }
        finally
        {
            _subqueryValues = previous;
            try { parameters?.ReleaseMemory(); }
            finally
            {
                metrics.EndInternalResult();
                metrics.ReleasePlainSelectMemory(resultBytes + frameBytes);
            }
        }
    }

    private LateralCache CreateLateralCache(SqlSubqueryValues? parent, SqlStatementContext statement)
        => new(parent, statement.Metrics, _definitions.StatementMemoryBudget);

    // Independent subquery slots inside a rescanned body live across all of its calls.
    // An existing budgeted parent already owns these slots. Otherwise this join owns them.
    [DebuggerDisplay("LATERAL statement cache")]
    [DebuggerTypeProxy(typeof(LateralCache.DebugView))]
    private sealed class LateralCache : IDisposable
    {
        private readonly SqlStatementMetrics _metrics;
        private readonly long _bytes;
        internal SqlSubqueryValues Values { get; }

        internal LateralCache(SqlSubqueryValues? parent, SqlStatementMetrics metrics, long budget)
        {
            _metrics = metrics;
            if (SkipLateralReservation?.Invoke("cache-frame", metrics) != true)
            {
                metrics.ReservePlainSelectMemory(512, budget);
                _bytes = 512;
            }
            try
            {
                SkipLateralReservation?.Invoke("cache-frame.admitted", metrics);
                Values = SqlSubqueryValues.WithMemory(parent, -1, [], false, metrics, budget, ownStatementValues: true);
            }
            catch { metrics.ReleasePlainSelectMemory(_bytes); throw; }
        }

        void IDisposable.Dispose()
        {
            try { Values.ReleaseMemory(); }
            finally { _metrics.ReleasePlainSelectMemory(_bytes); }
        }

        private sealed class DebugView { public DebugView(LateralCache value) { } }
    }

    [DebuggerDisplay("LATERAL {_owner,nq} rows = {Rows.Count}")]
    [DebuggerTypeProxy(typeof(LateralRows.DebugView))]
    private sealed class LateralRows : IDisposable
    {
        private readonly SqlPlanExecutor _executor;
        private readonly string _owner;
        private SqlSelectMemory _memory;

        internal LateralRows(SqlPlanExecutor executor, string owner) { _executor = executor; _owner = owner; }
        internal List<object?[]> Rows { get; } = new();

        internal void Add(object?[] row)
        {
            if (SkipLateralReservation?.Invoke(_owner, _executor._metrics!) != true)
            { _executor.ReserveSelectRow(ref _memory, row); }
            if (SkipLateralReservation is { } observe) { observe(_owner + ".admitted", _executor._metrics!); }
            Rows.Add(row);
        }

        void IDisposable.Dispose() => Clear();

        internal void Clear()
        {
            Rows.Clear();
            Rows.Capacity = 0;
            _executor.ReleaseSelectMemory(ref _memory);
        }

        private sealed class DebugView { public DebugView(LateralRows value) { } }
    }
}
