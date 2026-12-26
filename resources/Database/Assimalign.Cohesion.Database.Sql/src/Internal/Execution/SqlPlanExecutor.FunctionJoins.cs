using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // A series in a grouped or parameterized tree must remain pull-driven all
    // the way to the root. Hold one left frame per active loop. FULL still needs
    // its budgeted hash build to find unmatched right rows.
    private async IAsyncEnumerable<object?[]> ReadFunctionJoinAsync(SqlJoinPlan plan, SqlStatementContext statement,
        Func<int, IEnumerable<object?[]>> readInput, [EnumeratorCancellation] CancellationToken token)
    {
        using var cache = _subqueryValues?.MemoryMetrics is null ? CreateLateralCache(_subqueryValues, statement) : null;
        statement.Metrics.JoinAccessPaths = plan.Steps.MapToArray(step => step is SqlLateralLoopStep ? "lateral-loop" :
            step.Hash is null ? "join-scan" : "join-hash");
        var parent = cache?.Values ?? _subqueryValues;
        var evaluator = ExecutionEvaluator(_subqueryValues, token);
        await foreach (var row in Read(plan.Tree!, null).ConfigureAwait(false)) { yield return row; }

        async IAsyncEnumerable<object?[]> Read(SqlJoinTree node, object?[]? prefix)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            token.ThrowIfCancellationRequested();
            if (node.Step is not { } step)
            {
                var binding = plan.Bindings[node.Binding];
                if (binding.Source.Derived is SqlLateralRelation lateral)
                {
                    await foreach (var row in ReadFunctionInputAsync(lateral, prefix!, parent, statement, token).ConfigureAwait(false))
                    { yield return JoinInput(row); }
                }
                else
                {
                    foreach (var row in readInput(node.Binding)) { yield return JoinInput(row); }
                }
                yield break;

                object?[] JoinInput(object?[] row)
                {
                    var locking = plan as SqlLockJoinPlan;
                    var joined = prefix is null ? new object?[locking?.Width ?? plan.Columns.Count] : (object?[])prefix.Clone();
                    if (locking is not null) { locking.CopyInput(row, node.Binding, joined); }
                    else { row.CopyTo(joined, binding.Offset); }
                    return joined;
                }
            }

            using var hash = step.Hash is { } keys ? new SqlHashJoinTable(keys, statement.Metrics,
                _definitions.StatementMemoryBudget, trackUnmatched: step.Kind == SqlJoinType.FullOuter, evaluator: evaluator) : null;
            bool built = hash is null;
            if (step.Kind == SqlJoinType.FullOuter) { await BuildAsync().ConfigureAwait(false); }
            await foreach (var left in Read(node.Left!, prefix).ConfigureAwait(false))
            {
                // Without a left row there is no pair, and a key that can fail is not evaluated.
                if (!built) { await BuildAsync().ConfigureAwait(false); }
                SqlSelectMemory retained = default;
                try
                {
                    ReserveSelectRow(ref retained, left);
                    bool matched = false;
                    if (hash is null)
                    {
                        await foreach (var pair in Read(node.Right!, left).ConfigureAwait(false))
                        {
                            if (!await MatchesAsync(pair).ConfigureAwait(false)) { continue; }
                            matched = true;
                            yield return pair;
                        }
                    }
                    else
                    {
                        foreach (int index in hash.ProbeEntries(left, token))
                        {
                            var right = hash.RowAt(index);
                            var pair = (object?[])left.Clone();
                            foreach (int id in node.Right!.Leaves())
                            {
                                var input = plan.Bindings[id];
                                Array.Copy(right, input.Offset, pair, input.Offset, input.Source.Columns.Count);
                            }
                            (plan as SqlLockJoinPlan)?.MergeMarks(pair, right);
                            if (!await MatchesAsync(pair).ConfigureAwait(false)) { continue; }
                            matched = true;
                            if (step.Kind == SqlJoinType.FullOuter) { hash.MarkMatched(index); }
                            yield return pair;
                        }
                    }
                    if (!matched && step.Kind is SqlJoinType.LeftOuter or SqlJoinType.RightOuter or SqlJoinType.FullOuter)
                    { yield return left; }
                }
                finally { ReleaseSelectMemory(ref retained); }
            }
            if (step.Kind == SqlJoinType.FullOuter)
            { foreach (var row in hash!.Unmatched(token)) { yield return row; } }

            async ValueTask BuildAsync()
            {
                built = true;
                await foreach (var right in Read(node.Right!, prefix).ConfigureAwait(false)) { hash!.Add(right, token); }
            }

            async ValueTask<bool> MatchesAsync(object?[] pair)
            {
                token.ThrowIfCancellationRequested();
                statement.Metrics.RecordJoinCandidate();
                if (statement.Metrics.Analysis(step) is { } work) { work.Candidates++; }
                await PrepareSubqueriesAsync(step.Residual, pair, statement, token).ConfigureAwait(false);
                return evaluator.Matches(step.Residual, pair);
            }
        }
    }

    private IAsyncEnumerable<object?[]> ReadFunctionInputAsync(SqlLateralRelation lateral, object?[] prefix,
        SqlSubqueryValues? parent, SqlStatementContext statement, CancellationToken token)
        => lateral.Query is SqlRowScanPlan { StreamsRows: true } scan
            ? ReadLateralScanAsync(scan, lateral, prefix, parent, statement, token)
            : ReadRecursiveLateralInputAsync(lateral, prefix, parent, statement, token);

    private async IAsyncEnumerable<object?[]> ReadLateralScanAsync(SqlRowScanPlan scan, SqlLateralRelation lateral,
        object?[] prefix, SqlSubqueryValues? parent, SqlStatementContext statement, [EnumeratorCancellation] CancellationToken token)
    {
        var metrics = statement.Metrics;
        metrics.ReservePlainSelectMemory(1024, _definitions.StatementMemoryBudget);
        try
        {
            var frame = new SqlSubqueryValues(parent, lateral.ScopeId);
            frame.BeginRow(prefix);
            var work = metrics.Analysis(lateral);
            if (work is not null) { work.LateralExecutions++; }
            var arguments = await EvaluateScanInputsAsync(scan, frame, statement, token).ConfigureAwait(false);
            foreach (var row in ScanFunction(scan, arguments[0], frame, statement, token))
            {
                if (work is not null) { work.Candidates++; }
                yield return row;
            }
        }
        finally { metrics.ReleasePlainSelectMemory(1024); }
    }
}
