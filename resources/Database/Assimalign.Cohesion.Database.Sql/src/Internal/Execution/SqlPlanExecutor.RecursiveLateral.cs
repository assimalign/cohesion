using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Preserve the ordinary pull iterator and its allocation layout.
    private IAsyncEnumerable<object?[]> ReadRecursiveJoinAsync(SqlJoinPlan plan, SqlSubqueryValues? frame,
        SqlStatementContext statement, CancellationToken cancellationToken)
        => !HasLateralLoop(plan)
            ? ReadIndependentRecursiveJoinAsync(plan, frame, statement, cancellationToken)
            : frame is null
                ? ReadRootRecursiveLateralJoinAsync(plan, statement, cancellationToken)
                : ReadRecursiveLateralJoinAsync(plan, frame, frame, statement, cancellationToken);

    private async IAsyncEnumerable<object?[]> ReadRootRecursiveLateralJoinAsync(SqlJoinPlan plan,
        SqlStatementContext statement, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var cache = CreateLateralCache(null, statement);
        await foreach (var row in ReadRecursiveLateralJoinAsync(plan, null, cache.Values, statement, cancellationToken).ConfigureAwait(false))
        { yield return row; }
    }

    // Recursive term frames share independent slots across working frontiers. ON and source
    // reads use their lexical frame while a frame-less root owns an independent-slot cache.
    private async IAsyncEnumerable<object?[]> ReadRecursiveLateralJoinAsync(SqlJoinPlan plan,
        SqlSubqueryValues? frame, SqlSubqueryValues bodyParent, SqlStatementContext statement,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var table in plan.Bindings.Select(b => b.Source.Table).OfType<SqlCatalogTable>()
            .DistinctBy(t => t.ObjectId).OrderBy(t => t.ObjectId))
        {
            await statement.Coordinator.LockManager.AcquireAsync(statement.Transaction.Sequence,
                LockResource.Object(table.ObjectId), LockMode.IntentShared, cancellationToken).ConfigureAwait(false);
            if (_isDml || !_catalog.IsTruncatedTable(table)) { EnsureCurrentDefinition(table); }
        }
        if (plan.Bindings.Any(b => b.Source.View is not null)) { _ = statement.RequireCatalogSnapshot(); }
        var root = RecursiveJoinTree(plan);
        statement.Metrics.JoinAccessPaths = plan.Steps.Select(step => step is SqlLateralLoopStep
            ? "lateral-loop" : step.Access is { } access ? "join-seek:" + access.Index.Name : "join-scan").ToArray();
        await foreach (var row in ReadNode(root).ConfigureAwait(false)) { yield return row; }

        async IAsyncEnumerable<object?[]> ReadNode(SqlJoinTree node, object?[]? outer = null, SqlJoinIndexPath? access = null)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Step is not { } step)
            {
                await foreach (var row in ReadInput(node.Binding, outer, access).ConfigureAwait(false)) { yield return row; }
                yield break;
            }
            // FULL needs the right side's match bitmap. Preserved-side LEFT/RIGHT
            // and INNER inputs retain their pull behavior, including shared CTEs.
            using IDisposable? rightOwner = step.Kind == SqlJoinType.FullOuter
                ? new RecursiveRows(RecursiveState!.Memory)
                : step is not SqlLateralLoopStep && HasParameterizedInput(node.Right!, plan)
                    ? new RecursiveLateralReplay(this) : null;
            bool[]? matchedRight = null;
            long bitmapBytes = 0;
            if (rightOwner is RecursiveRows rightRows)
            {
                await foreach (var row in ReadNode(node.Right!, outer).ConfigureAwait(false)) { rightRows.Add(row); }
                bitmapBytes = 24L + rightRows.Count;
                RecursiveState!.Memory.Reserve(bitmapBytes);
                matchedRight = new bool[rightRows.Count];
            }
            try
            {
                await foreach (var left in ReadNode(node.Left!, outer).ConfigureAwait(false))
                {
                    RecursiveState!.Memory.Retain(left);
                    try
                    {
                        bool matched = false;
                        int rightIndex = 0;
                        await foreach (var right in Candidates(left).ConfigureAwait(false))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            statement.Metrics.RecordJoinCandidate();
                            if (statement.Metrics.Analysis(step) is { } work) { work.Candidates++; }
                            var joined = (object?[])left.Clone();
                            foreach (int binding in node.Right!.Leaves())
                            {
                                var input = plan.Bindings[binding];
                                Array.Copy(right, input.Offset, joined, input.Offset, input.Source.Columns.Count);
                            }
                            await PrepareRecursiveExpressionAsync(step.Condition, joined, frame, statement, cancellationToken).ConfigureAwait(false);
                            if (ExecutionEvaluator(frame, cancellationToken).Matches(step.Condition, joined))
                            {
                                matched = true;
                                if (matchedRight is not null) { matchedRight[rightIndex] = true; }
                                yield return joined;
                            }
                            rightIndex++;
                        }
                        if (!matched && step.Kind is SqlJoinType.LeftOuter or SqlJoinType.RightOuter or SqlJoinType.FullOuter)
                        { yield return left; }
                    }
                    finally { RecursiveState!.Memory.ReleaseRow(left); }
                }
                if (matchedRight is not null)
                {
                    for (int index = 0; index < matchedRight.Length; index++)
                    { cancellationToken.ThrowIfCancellationRequested(); if (!matchedRight[index]) { yield return ((RecursiveRows)rightOwner!)[index]; } }
                }
            }
            finally { RecursiveState!.Memory.Release(bitmapBytes); }

            async IAsyncEnumerable<object?[]> Candidates(object?[] left)
            {
                if (rightOwner is RecursiveRows rows)
                { for (int index = 0; index < rows.Count; index++) { yield return rows[index]; } }
                else if (rightOwner is RecursiveLateralReplay replay)
                {
                    // This RHS depends on an earlier subtree, never on this node's left
                    // input. Keep the first scan demand-driven and replay it for later left rows.
                    if (replay.Complete)
                    {
                        foreach (var row in replay.Rows.Rows) { cancellationToken.ThrowIfCancellationRequested(); yield return row; }
                    }
                    else
                    {
                        await foreach (var row in ReadNode(node.Right!, outer).ConfigureAwait(false))
                        { replay.Rows.Add(row); yield return row; }
                        replay.Complete = true;
                    }
                }
                else
                {
                    await foreach (var row in ReadNode(node.Right!, left, step.Access).ConfigureAwait(false)) { yield return row; }
                }
            }
        }

        async IAsyncEnumerable<object?[]> ReadInput(int binding, object?[]? outer, SqlJoinIndexPath? access)
        {
            var input = plan.Bindings[binding];
            var source = input.Source;
            var filter = plan.Inputs.Count == 0 ? null : plan.Inputs[binding].Filter;
            await foreach (var row in (source.Derived is SqlLateralRelation lateral
                ? ReadRecursiveLateralInputAsync(lateral, outer!, bodyParent, statement, cancellationToken)
                : InputRows()).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (statement.Metrics.Analysis(input) is { } work) { work.Candidates++; }
                // A right subtree inherits the earlier bindings from the current prefix.
                // Keep the pull iterator so a parent LIMIT can close a recursive producer.
                var joined = outer is null ? new object?[plan.Columns.Count] : (object?[])outer.Clone();
                row.CopyTo(joined, input.Offset);
                if (!ExecutionEvaluator(null, cancellationToken).Matches(filter, joined)) { continue; }
                yield return joined;
            }

            async IAsyncEnumerable<object?[]> InputRows()
            {
                if (source.Derived is { } derived)
                {
                    await foreach (var row in ReadRecursiveRelationAsync(derived, frame, statement, cancellationToken).ConfigureAwait(false))
                    { yield return row; }
                    yield break;
                }
                IEnumerable<object?[]> rows;
                if (source.Table is not { } table) { rows = ReadSystemRelation(source.View!, statement, cancellationToken); }
                else if (access is not null && outer is not null && TryResolveSeekTree(table, access.Index, out var index))
                {
                    var values = JoinProbeValues(access, outer);
                    rows = values is null ? [] : SeekRows(table, new SqlIndexSeekPath(access.Index, values, null, null),
                        index, statement, cancellationToken).Select(row => row.Values);
                }
                else
                {
                    rows = plan.Inputs.Count == 0 ? Scan(table, statement, cancellationToken).Select(row => row.Values)
                        : EnumerateRows(table, plan.Inputs[binding].Access, statement, cancellationToken).Select(row => row.Values);
                }
                foreach (var row in rows) { cancellationToken.ThrowIfCancellationRequested(); yield return row; }
            }
        }
    }

    private static bool HasParameterizedInput(SqlJoinTree node, SqlJoinPlan plan)
    {
        foreach (int binding in node.Leaves())
        { if (plan.Bindings[binding].Source.Derived is SqlLateralRelation) { return true; } }
        return false;
    }

    [System.Diagnostics.DebuggerDisplay("LATERAL replay complete = {Complete}")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(RecursiveLateralReplay.DebugView))]
    private sealed class RecursiveLateralReplay : IDisposable
    {
        internal RecursiveLateralReplay(SqlPlanExecutor executor) { Rows = new LateralRows(executor, "joined"); }
        internal LateralRows Rows { get; }
        internal bool Complete { get; set; }
        void IDisposable.Dispose() => Rows.Clear();

        private sealed class DebugView { public DebugView(RecursiveLateralReplay value) { } }
    }

    private async IAsyncEnumerable<object?[]> ReadRecursiveLateralInputAsync(SqlLateralRelation relation, object?[] outer,
        SqlSubqueryValues? frame, SqlStatementContext statement, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var inner = new LateralRows(this, "inner");
        await ReadLateralBodyAsync(relation, outer, frame, statement, inner, cancellationToken).ConfigureAwait(false);
        foreach (var row in inner.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return row;
        }
    }

}
