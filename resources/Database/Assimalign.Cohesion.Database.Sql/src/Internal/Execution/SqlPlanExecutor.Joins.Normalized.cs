using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Optional deterministic test observation; no counters or callback state per statement.
    internal static Action<string, SqlStatementMetrics, CancellationToken>? FullJoinProgress { get; set; }

    /// <summary>Executes normalized joins, including FULL's independently tracked build rows.</summary>
    private async IAsyncEnumerable<object?[]> EnumerateNormalizedJoinRowsAsync(SqlJoinPlan plan,
        SqlStatementContext statement, Func<int, IEnumerable<object?[]>> readInput,
        [EnumeratorCancellation] CancellationToken cancellationToken, SqlJoinRowMode mode = SqlJoinRowMode.None)
    {
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        var indexes = new Dictionary<SqlJoinStep, BTreeIndex>(ReferenceEqualityComparer.Instance);
        var paths = new string[plan.Steps.Count];
        for (int i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            if (step.Access is { } access && TryResolveSeekTree(plan.Bindings[access.InnerBinding].Source.Table!, access.Index, out var tree))
            {
                indexes.Add(step, tree);
            }
            paths[i] = step.Hash is not null ? "join-hash" : indexes.ContainsKey(step) ? $"join-seek:{step.Access!.Index.Name}" : "join-scan";
        }
        statement.Metrics.JoinAccessPaths = paths;
        // Postorder work avoids recursive MoveNext/async calls for arbitrarily long join chains.
        // Each child result is released after its parent consumes it.
        var pending = new Stack<(SqlJoinTree Node, int Phase)>();
        var results = new Dictionary<SqlJoinTree, (SelectJoinBuffer Rows, int Start, int End)>(ReferenceEqualityComparer.Instance);
        var builds = new Dictionary<SqlJoinTree, SqlHashJoinTable>(ReferenceEqualityComparer.Instance);
        var sinks = new Dictionary<SqlJoinTree, SqlHashJoinTable>(ReferenceEqualityComparer.Instance);
        try
        {
            pending.Push((plan.Tree!, 0));
            while (pending.TryPop(out var next))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var node = next.Node;
                if (node.Step is not { } step)
                {
                    var binding = plan.Bindings[node.Binding];
                    var rows = new SelectJoinBuffer();
                    results.Add(node, (rows, binding.Offset, binding.Offset + binding.FrameWidth));
                    if (ReferenceEquals(node, plan.Tree!.Left) &&
                        (binding.Source.Derived is SqlJoinOperand || plan.Limit is not null && plan.OrderBy.Count == 0))
                    {
                        // The root reads this leaf once. Peek before starting a potentially
                        // expensive right side and let the buffer own the cursor until then.
                        var cursor = readInput(node.Binding).GetEnumerator();
                        rows.Memory.Spool = cursor;
                        if (!cursor.MoveNext()) { ReleaseSpool(rows); }
                        continue;
                    }
                    foreach (var input in readInput(node.Binding))
                    {
                        if (ReferenceEquals(node, plan.Tree) && statement.Metrics.Analysis(plan) is { } work) { work.Candidates++; }
                        var frame = new object?[plan.Columns.Count];
                        input.CopyTo(frame, binding.Offset);
                        if ((mode & SqlJoinRowMode.StreamRoot) != 0 && ReferenceEquals(node, plan.Tree)) { yield return frame; }
                        else { Retain(node, frame, rows); }
                    }
                    (rows.Memory.Spool as SqlJoinInnerSpool)?.Seal(cancellationToken);
                    continue;
                }
                bool seek = indexes.TryGetValue(step, out var index);
                if (next.Phase == 0)
                {
                    if (statement.Metrics.IsAnalyzing && step.Hash is not null)
                    { statement.Metrics.RecordHashSpillPolicy(step, _definitions.StatementMemoryBudget >= 262144 && (mode & SqlJoinRowMode.AllowSpill) != 0 && CanSpillJoinRows(plan, statement.Session)); }
                    pending.Push((node, 1));
                    pending.Push((node.Left!, 0));
                    continue;
                }
                var outer = results[node.Left!];
                if (next.Phase == 1)
                {
                    if (outer.Rows.Count == 0 && outer.Rows.Memory.Spool is null && step.Kind != SqlJoinType.FullOuter)
                    {
                        var (lowest, highest) = node.LeafBounds();
                        var last = plan.Bindings[highest];
                        results.Remove(node.Left!);
                        results.Add(node, ([], plan.Bindings[lowest].Offset, last.Offset + last.FrameWidth));
                        continue;
                    }
                    if (step.Hash is { } keys)
                    {
                        // Reserve while producing the inner subtree, before retaining its output.
                        // Nested builds share the same live grant and unwind together on failure.
                        if (outer.Rows.Memory.Bytes > 0 && (mode & SqlJoinRowMode.AllowSpill) != 0 &&
                            _definitions.StatementMemoryBudget >= 262144 &&
                            _definitions.StatementMemoryBudget - statement.Metrics.HashMemoryBytes < SqlHashJoinTable.HeaderBytes &&
                            statement.Metrics.RemainingHashMemory(_definitions.StatementMemoryBudget, SqlHashJoinTable.HeaderBytes) < SqlHashJoinTable.HeaderBytes &&
                            CanSpillMixedJoinBuild(plan, statement.Session))
                        { Drain(outer.Rows); }
                        var build = new SqlHashJoinTable(keys, statement.Metrics, _definitions.StatementMemoryBudget,
                            trackUnmatched: step.Kind == SqlJoinType.FullOuter, evaluator: evaluator);
                        builds.Add(node, build);
                        sinks.Add(node.Right!, build);
                    }
                    if (!seek)
                    {
                        pending.Push((node, 2));
                        pending.Push((node.Right!, 0));
                        continue;
                    }
                }
                (SelectJoinBuffer Rows, int Start, int End) inner = seek ? (new SelectJoinBuffer(), plan.Bindings[node.Right!.Binding].Offset,
                    plan.Bindings[node.Right.Binding].Offset + plan.Bindings[node.Right.Binding].FrameWidth) : results[node.Right!];
                var output = new SelectJoinBuffer();
                results.Add(node, (output, Math.Min(outer.Start, inner.Start), Math.Max(outer.End, inner.End)));
                SqlHashJoinTable? hash = null;
                try
                {
                    builds.Remove(node, out hash);
                    sinks.Remove(node.Right!);
                    // A staged probe releases its writer, then needs a reader and
                    // two decoded frames. A fitting hash can occupy that difference.
                    if (hash is { IsSpilled: false } && outer.Rows.Memory.Spool is SqlStagedSortSource staged &&
                        _definitions.StatementMemoryBudget >= 262144 && CanSpillMixedJoinBuild(plan, statement.Session))
                    {
                        staged.Seal(cancellationToken);
                        if (staged.ReadReservation > statement.Metrics.RemainingHashMemory(
                            _definitions.StatementMemoryBudget, staged.ReadReservation))
                        { hash.Spill(statement.Session!, null, cancellationToken); }
                    }
                    if (statement.Metrics.IsAnalyzing && hash is not null)
                    { statement.Metrics.RecordHashSpillStatus(step, hash.IsSpilled); }
                    foreach (var left in ReadRows(outer.Rows))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        bool matched = false;
                        foreach (var candidate in Candidates(left))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            statement.Metrics.RecordJoinCandidate();
                            if (statement.Metrics.Analysis(step) is { } work) { work.Candidates++; }
                            var joined = (object?[])left.Clone();
                            var right = candidate.Row;
                            if (seek) { right.CopyTo(joined, inner.Start); }
                            else { right.AsSpan(inner.Start, inner.End - inner.Start).CopyTo(joined.AsSpan(inner.Start)); }
                            if (ReferenceEquals(node, plan.Tree) && plan.Bindings[^1].TracksPresence)
                            { joined[^1] = 1L; }
                            await PrepareSubqueriesAsync(step.Residual, joined, statement, cancellationToken).ConfigureAwait(false);
                            if (!evaluator.Matches(step.Residual, joined)) { continue; }
                            matched = true;
                            if (step.Kind == SqlJoinType.FullOuter)
                            {
                                hash!.MarkMatched(candidate.Entry);
                                FullJoinProgress?.Invoke("match", statement.Metrics, cancellationToken);
                            }
                            if ((mode & SqlJoinRowMode.StreamRoot) != 0 && ReferenceEquals(node, plan.Tree)) { yield return joined; }
                            else { Retain(node, joined, output); }
                        }
                        if (!matched && step.Kind is SqlJoinType.LeftOuter or SqlJoinType.RightOuter or SqlJoinType.FullOuter)
                        {
                            if ((mode & SqlJoinRowMode.StreamRoot) != 0 && ReferenceEquals(node, plan.Tree)) { yield return left; }
                            // An in-memory child still owns this unmatched row.
                            // A parent build must not overwrite its charged cells.
                            else { Retain(node, left, output, borrowed: outer.Rows.Count != 0); }
                        }
                    }
                    if (step.Kind == SqlJoinType.FullOuter)
                    {
                        // Probe input is exhausted. Release its rows/readers before the
                        // unmatched ordinal merge claims the remaining shared grant/quota.
                        if (SqlHashSpillMetrics.For(statement.Metrics)?.JoinStatement is not null)
                        {
                            ReleaseSelectRows(ref outer.Rows.Memory, outer.Rows);
                            ReleaseSpool(outer.Rows); outer.Rows.Clear();
                        }
                        foreach (var row in hash!.Unmatched(cancellationToken))
                        {
                            FullJoinProgress?.Invoke("unmatched", statement.Metrics, cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            if ((mode & SqlJoinRowMode.StreamRoot) != 0 && ReferenceEquals(node, plan.Tree)) { yield return row; }
                            else { Retain(node, row, output); }
                        }
                    }

                    IEnumerable<(object?[] Row, int Entry)> Candidates(object?[] left)
                    {
                        if (hash is not null)
                        {
                            var owner = step.Hash!.OuterExpressions is null ? null :
                                ProbeSpillOwner(plan, (mode & SqlJoinRowMode.AllowSpill) != 0 ? statement.Session : null);
                            foreach (int entry in hash.ProbeEntries(left, cancellationToken, owner, step)) { yield return (hash.RowAt(entry), entry); }
                            yield break;
                        }
                        IEnumerable<object?[]> candidates = ReadNestedLoopInner(inner.Rows, inner.Rows.Memory, cancellationToken);
                        if (seek)
                        {
                            var access = step.Access!;
                            var values = JoinProbeValues(access, left);
                            var binding = plan.Bindings[access.InnerBinding];
                            candidates = values is null ? [] : RowValues(SeekRows(binding.Source,
                                new SqlIndexSeekPath(access.Index, values), index!, statement, cancellationToken, target: binding.IsTarget));
                        }
                        foreach (var row in candidates) { yield return (row, -1); }
                    }
                }
                finally
                {
                    hash?.Dispose();
                    ReleaseSelectRows(ref outer.Rows.Memory, outer.Rows);
                    // The iterator can hoist these lists beyond their dictionary entries.
                    // Drop consumed cells as soon as their charge is released.
                    ReleaseSpool(outer.Rows);
                    outer.Rows.Clear();
                    if (!seek) { ReleaseSelectRows(ref inner.Rows.Memory, inner.Rows); }
                    ReleaseSpool(inner.Rows);
                    inner.Rows.Clear();
                }
                (output.Memory.Spool as SqlJoinInnerSpool)?.Seal(cancellationToken);
                results.Remove(node.Left!);
                results.Remove(node.Right!);
            }
            foreach (var row in ReadRows(results[plan.Tree!].Rows))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return row;
            }
        }
        finally
        {
            foreach (var build in builds.Values) { build.Dispose(); }
            foreach (var result in results.Values) { ReleaseSpool(result.Rows); ReleaseSelectMemory(ref result.Rows.Memory); }
        }

        void ReleaseSpool(SelectJoinBuffer buffer)
        {
            var spool = buffer.Memory.Spool;
            if (spool is null) { return; }
            buffer.Memory.Spool = null;
            try { spool.Dispose(); }
            catch (SqlExecutionException cleanup) when (cleanup.Diagnostics[0].Code == "CK05005")
            { SqlHashSpillMetrics.JoinCleanup(statement.Metrics, cleanup); }
        }
        SelectJoinRows ReadRows(SelectJoinBuffer buffer)
        {
            if (buffer.Memory.Spool is IEnumerator<object?[]> cursor)
            {
                return new(ProbeRows(cursor, plan.Bindings[plan.Tree!.Left!.Binding].Offset, plan.Columns.Count).GetEnumerator());
            }
            if (buffer.Memory.Spool is SqlJoinInnerSpool innerSpool) { return new(innerSpool.Read(cancellationToken).GetEnumerator()); }
            if (buffer.Memory.Spool is not SqlStagedSortSource source) { return new(buffer); }
            source.Seal(cancellationToken); return new(source.Read(cancellationToken).GetEnumerator());
        }

        // ReleaseSpool closes the cursor even when the build fails or no more pairs are needed.
        static IEnumerable<object?[]> ProbeRows(IEnumerator<object?[]> cursor, int start, int width)
        {
            do
            {
                var frame = new object?[width];
                cursor.Current.CopyTo(frame, start);
                yield return frame;
            } while (cursor.MoveNext());
        }

        void Drain(SelectJoinBuffer kept)
        {
            _ = SqlHashSpillMetrics.JoinTemp(statement.Metrics, statement.Session!);
            SqlStagedSortSource.Add(kept, null, ref kept.Memory, statement.Metrics,
                _definitions.StatementMemoryBudget, statement.Session!, cancellationToken, sequential: true);
        }

        void Retain(SqlJoinTree node, object?[] row, SelectJoinBuffer buffer, bool borrowed = false)
        {
            if (sinks.TryGetValue(node, out var sink))
            {
                // A reservation may fail after evaluation. Hand the very same frame
                // to the spill writer, including the row that crossed the grant.
                row = sink.PrepareBuild(row, borrowed);
                try { sink.AddPrepared(row, cancellationToken); }
                catch (SqlExecutionException error) when ((mode & SqlJoinRowMode.AllowSpill) != 0
                    && error.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode && CanSpillMixedJoinBuild(plan, statement.Session))
                {
                    if (statement.Metrics.IsStageResult || !CanSpillJoinRows(plan, statement.Session)) { SqlOperatorSpillRefusal.Record(statement.Metrics, error); }
                    if (sink.NeedsRoom(row, cancellationToken))
                    {
                        // The left input is dormant until this build completes. Drain
                        // it before the hash exports even its first resident entry.
                        foreach (var (parent, build) in builds)
                        {
                            if (!ReferenceEquals(build, sink)) { continue; }
                            var kept = results[parent.Left!].Rows;
                            if (kept.Memory.Bytes > 0) { Drain(kept); }
                            break;
                        }
                    }
                    sink.Spill(statement.Session!, row, cancellationToken, error);
                }
                FullJoinProgress?.Invoke("build", statement.Metrics, cancellationToken);
            }
            else
            {
                if (buffer.Memory.Spool is SqlJoinInnerSpool spool) { spool.Append(row, cancellationToken); return; }
                if (buffer.Memory.Spool is SqlStagedSortSource source) { source.Append(row, cancellationToken); return; }
                try { RetainSelectRow(ref buffer.Memory, row); buffer.Add(row); }
                catch (SqlExecutionException error) when ((mode & SqlJoinRowMode.AllowSpill) != 0
                    && error.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode
                    && (CanSpillJoinRows(plan, statement.Session) || CanSpillNestedLoopRows(plan, statement.Session)))
                {
                    if (CanSpillJoinRows(plan, statement.Session))
                    {
                        SqlOperatorSpillRefusal.RecordOutputHandoff(statement.Metrics, error);
                        _ = SqlHashSpillMetrics.JoinTemp(statement.Metrics, statement.Session!);
                        SqlStagedSortSource.Add(buffer, row, ref buffer.Memory, statement.Metrics, _definitions.StatementMemoryBudget, statement.Session!, cancellationToken,
                            sequential: node.Step?.Hash is { Computed: true });
                    }
                    else { SqlJoinInnerSpool.Add(buffer, row, ref buffer.Memory, statement.Metrics, _definitions.StatementMemoryBudget, statement.Session!, error, cancellationToken); }
                }
            }
        }
    }

    [Flags]
    private enum SqlJoinRowMode : byte { None = 0, StreamRoot = 1, AllowSpill = 2 }

    private sealed class SelectJoinBuffer : List<object?[]>
    {
        internal SqlSelectMemory Memory;
    }

    // The ordinary foreach had a 24-byte List.Enumerator. Keep two reference slots
    // and two scalar slots, with no boxed IEnumerable/Enumerator on fitting buffers.
    // Buffers are private and never mutated until their consumer has finished.
    private readonly struct SelectJoinRows
    {
        private readonly object _source;
        internal SelectJoinRows(object source) { _source = source; }
        public Enumerator GetEnumerator() => new(_source);
        internal struct Enumerator : IDisposable
        {
            private readonly object _source;
            private int _index;
            private readonly bool _spilled;
            private object?[] _current;
            internal Enumerator(object source)
            { _source = source; _index = 0; _spilled = source is not SelectJoinBuffer; _current = null!; }
            public object?[] Current => _current;
            public bool MoveNext()
            {
                if (_spilled)
                {
                    var reader = (IEnumerator<object?[]>)_source;
                    if (!reader.MoveNext()) { _current = null!; return false; }
                    _current = reader.Current; return true;
                }
                var rows = (SelectJoinBuffer)_source;
                if (_index >= rows.Count) { _current = null!; return false; }
                _current = rows[_index++]; return true;
            }
            public void Dispose() { if (_spilled) { ((IDisposable)_source).Dispose(); } }
        }
    }
}
