using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    /// <summary>
    /// Executes a correlated index join, bounded hash build or buffered nested loop. All inputs
    /// use the same captured statement snapshot, including every index cursor.
    /// Table intent locks protect definitions; MVCC readers need no FK row locks.
    /// </summary>
    private async Task<DatabaseResult> ExecuteJoinAsync(SqlJoinPlan plan, SqlStatementContext statement, CancellationToken cancellationToken, SqlDatabaseSession? spillOwner = null, SqlGroupPlan? hashInput = null)
    {
        RecordJoinSpillPolicies(plan, statement.Metrics, spillOwner);
        SqlSelectMemory matchBytes = default;
        var (derivedRows, derivedBytes) = await PrepareJoinInputsAsync(plan, statement, cancellationToken).ConfigureAwait(false);
        List<object?[]>? matches = null;
        try
        {
            var sharedColumns = new bool[plan.Columns.Count];
            var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken, sharedColumns);
            var sourceOwner = spillOwner is not null && plan.OrderBy is not SqlDistinctOnOrdering && plan.OrderBy.Count > 0 && HasSequenceProjection(plan.Projections) && !OrderingUsesSequence(plan.Projections, plan.OrderByProjections?.Values)
                ? null : spillOwner;
            // Keep a correlated WHERE and projection in the same frame. Scalar JSON
            // can also reach this path without an expression reserve. Its projection
            // must finish before the next predicate, including on a failing row.
            if (plan.OrderBy.Count == 0 && !_definitions.ForceSelectRetentionBasePath &&
                (plan.IsDistinct || _subqueryValues is { HasCorrelatedQueries: true } ||
                    CanPipelineSource && RecursiveState is null && SqlJsonPathExecution.IsStatement(statement.Metrics)))
            {
                return await ProjectJoinRowsAsync(plan, statement, sharedColumns, derivedRows, evaluator,
                    cancellationToken, null, spillOwner, hashInput).ConfigureAwait(false);
            }
            long qualifying = 0;
            matches = new List<object?[]>();
            await foreach (var row in EnumerateJoinRowsAsync(plan, statement, sharedColumns, cancellationToken, derivedRows, streamRoot: true, spillOwner: spillOwner).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await PrepareSubqueriesAsync(plan.Where, row, statement, cancellationToken).ConfigureAwait(false);
                if (evaluator.Matches(plan.Where, row))
                {
                    if (RetainStagedSortSource(matches, row, ref matchBytes, plan.OrderBy,
                        sourceOwner, cancellationToken, hashInput: hashInput)) { matches.Add(row); }
                    if (plan.OrderBy.Count == 0 && !plan.IsDistinct && plan.Limit is { } limit &&
                        ++qualifying - (plan.Offset?.Count ?? 0) >= limit.Count) { break; }
                }
            }

            _definitions.ObserveSelectRetention?.Invoke("join-matches", false, matches.Count);
            if (matchBytes.Spool is SqlOutputSpool outputSource)
            {
                return MaterializeSelect(outputSource.Read(cancellationToken), plan.Projections, [], plan.Limit, plan.Offset,
                    plan.IsDistinct, evaluator, plan.OrderByProjections, cancellationToken, spillOwner: spillOwner);
            }
            if (matchBytes.Spool is SqlStagedSortSource spooled)
            {
                if (hashInput is not null)
                {
                    spooled.Seal(cancellationToken);
                    var input = new HashGroupInput(((DatabaseResultSet)MaterializeProjected(plan.Projections, [])).Columns,
                        spooled, plan.Projections, evaluator);
                    matchBytes.Spool = null; return input;
                }
                return MaterializeStagedSort(spooled, plan.Projections, plan.OrderBy, plan.Limit, plan.Offset, plan.IsDistinct,
                    evaluator, plan.OrderByProjections, cancellationToken,
                    plan.OrderBy is not SqlDistinctOnOrdering && plan.OrderByProjections is not { Count: > 0 } && plan.Projections.Exists(p => ContainsVolatileCall(p.Value)));
            }
            if (_subqueryValues is { HasCorrelatedQueries: true })
            {
                return await MaterializeCorrelatedSelectAsync(matches, plan.Projections, plan.OrderBy, plan.Limit, plan.Offset,
                    plan.IsDistinct, evaluator, statement, cancellationToken).ConfigureAwait(false);
            }
            return MaterializeSelect(matches, plan.Projections, plan.OrderBy, plan.Limit, plan.Offset,
                plan.IsDistinct, evaluator, plan.OrderByProjections, cancellationToken, spillOwner: spillOwner, hashInput: hashInput);
        }
        catch (Exception exception) { if (matches is not null) { SqlOutputSpool.Release(ref matchBytes, exception); SqlStagedSortSource.Release(ref matchBytes, exception); } throw; }
        finally
        {
            try
            {
                if (matches is not null)
                {
                    try { SqlOutputSpool.Release(ref matchBytes); }
                    catch (SqlExecutionException) { /* Storage counted cleanup; preserve the computed result. */ }
                    SqlStagedSortSource.Release(ref matchBytes);
                }
            }
            finally { ReleaseSelectMemory(ref matchBytes); ReleaseSelectMemory(ref derivedBytes); }
        }
    }

    private async ValueTask<DatabaseResult> ExecutePipelinedJoinAsync(SqlJoinPlan plan,
        SqlStatementContext statement, CancellationToken cancellationToken, int? retainRows = null, SqlDatabaseSession? spillOwner = null, SqlGroupPlan? hashInput = null)
    {
        RecordJoinSpillPolicies(plan, statement.Metrics, spillOwner);
        var (derivedRows, derivedBytes) = await PrepareJoinInputsAsync(plan, statement, cancellationToken).ConfigureAwait(false);
        try
        {
            var sharedColumns = new bool[plan.Columns.Count];
            var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken, sharedColumns);
            return await ProjectJoinRowsAsync(plan, statement, sharedColumns, derivedRows, evaluator, cancellationToken, retainRows, spillOwner, hashInput).ConfigureAwait(false);
        }
        finally { ReleaseSelectMemory(ref derivedBytes); }
    }

    private void RecordJoinSpillPolicies(SqlJoinPlan plan, SqlStatementMetrics metrics, SqlDatabaseSession? spillOwner)
    {
        if (!metrics.IsAnalyzing) { return; }
        bool allowed = _definitions.StatementMemoryBudget >= 262144 && CanSpillJoinRows(plan, spillOwner);
        foreach (var step in plan.Steps)
        { if (step.Hash is not null) { metrics.RecordHashSpillPolicy(step, allowed); } }
    }

    // Keep the same relation, lock and snapshot order for every join consumer.
    private async ValueTask<(Dictionary<SqlDerivedRelation, List<object?[]>>? Rows, long Bytes)> PrepareJoinInputsAsync(SqlJoinPlan plan,
        SqlStatementContext statement, CancellationToken cancellationToken, bool locking = false)
    {
        if (plan.Inputs.Count != 0 && plan.Inputs[plan.FirstBinding] is OpenDriver { Rows: not null })
        { return (null, 0); }
        long derivedBytes = 0;
        try
        {
            Dictionary<SqlDerivedRelation, List<object?[]>>? derivedRows = null;
            foreach (var binding in plan.Bindings)
            {
                if (plan.IsEmpty || binding.Source.Derived is not { } derived || derived is SqlLateralRelation) { continue; }
                // Without an outer row nobody reads an operand, and an error inside it must not appear.
                // Other derived sources still validate text before choosing a hash.
                if (OptionalJoinOperand(plan, binding))
                {
                    derivedRows = DeferJoinOperand(derivedRows, derived);
                    continue;
                }
                var materialized = await PrepareJoinRelationAsync(derived, statement, cancellationToken).ConfigureAwait(false);
                if (derived.IsCorrelated) { derivedBytes += AdmitSelectRows(materialized, cancellationToken); }
                (derivedRows ??= new(ReferenceEqualityComparer.Instance))[derived] = materialized;
            }
            foreach (var table in TablesInLockOrder(plan.Bindings))
            {
                var resource = LockResource.Object(table.ObjectId);
                await (locking
                    ? AcquireReadLockAsync(statement, resource, LockMode.IntentShared, cancellationToken)
                    : statement.Coordinator.LockManager.AcquireAsync(statement.Transaction.Sequence,
                        resource, LockMode.IntentShared, cancellationToken)).ConfigureAwait(false);
                // Only read-only statements may use an immutable retired TRUNCATE owner.
                // INSERT sources and DML subqueries inherit the enclosing statement's check.
                if (_isDml || !_catalog.IsTruncatedTable(table)) { EnsureCurrentDefinition(table); }
            }
            // Require binding's image even when an empty outer input would skip virtual enumeration.
            if (plan.Bindings.Exists(binding => binding.Source.View is not null))
            {
                _ = statement.RequireCatalogSnapshot();
            }

            return (derivedRows, derivedBytes);
        }
        catch { ReleaseSelectMemory(ref derivedBytes); throw; }
    }

    /// <summary>
    /// Produces candidates in logical column order regardless of loop direction.
    /// An unindexed step without a safe hash key reads its inner once and uses a nested
    /// loop. Safe hash steps retain budgeted rows and probe only matching hash buckets.
    /// </summary>
    private IAsyncEnumerable<object?[]> EnumerateJoinRowsAsync(SqlJoinPlan plan, SqlStatementContext statement,
        bool[] sharedColumns, CancellationToken cancellationToken,
        IReadOnlyDictionary<SqlDerivedRelation, List<object?[]>>? derivedRows,
        bool streamRoot = false, SqlDatabaseSession? spillOwner = null)
    {
        if (plan.Inputs.Count != 0 && plan.Inputs[plan.FirstBinding] is OpenDriver { Rows: not null } open)
        { return open.RemainingAsync(); }
        plan = CheckDerivedText(plan, statement, derivedRows, cancellationToken);
        return CanStartAgain(plan)
            ? EnumerateJoinRowsWithRestartAsync(plan, statement, sharedColumns, cancellationToken, derivedRows, streamRoot, spillOwner)
            : EnumerateJoinPlanRowsAsync(plan, statement, sharedColumns, cancellationToken, derivedRows, streamRoot, spillOwner);
    }

    private async IAsyncEnumerable<object?[]> EnumerateJoinPlanRowsAsync(SqlJoinPlan plan, SqlStatementContext statement,
        bool[] sharedColumns, [EnumeratorCancellation] CancellationToken cancellationToken,
        IReadOnlyDictionary<SqlDerivedRelation, List<object?[]>>? derivedRows,
        bool streamRoot, SqlDatabaseSession? spillOwner)
    {
        // Every earlier step is retained by a later loop. Only the final index inner
        // is a fresh read for each delivered pair. Delivery detaches selected binary cells only.
        if (plan.IsEmpty) { yield break; }
        Array.Fill(sharedColumns, true);
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        var inputEvaluator = ExecutionEvaluator(null, cancellationToken);
        var inputIndexes = new BTreeIndex?[plan.Bindings.Count];
        for (int i = 0; i < plan.Inputs.Count; i++)
        {
            if (plan.Inputs[i].Access is not SqlIndexSeekPath seek ||
                !TryResolveSeekTree(plan.Bindings[i].Source.Table!, seek.Index, out var tree)) { continue; }
            inputIndexes[i] = tree;
            // Retention limits can keep a counted empty input late in a flat
            // INNER join. Check the actual range in the reader's snapshot before
            // building the prefix. A count by itself never suppresses a row.
            if (i != plan.FirstBinding && plan.Tree is null &&
                seek.Cost?.Estimate is { IsComplete: true, Count: 0 } &&
                plan.AddingStep(i)?.Kind != SqlJoinType.LeftOuter)
            {
                using var check = SeekRows(plan.Bindings[i].Source, seek, tree, statement, cancellationToken).GetEnumerator();
                if (!check.MoveNext()) { yield break; }
            }
        }
        RecordJoinSpillPolicies(plan, statement.Metrics, spillOwner);
        if (plan.Tree is not null)
        {
            // All tree inputs may be reused by a parent; delivery detaches selected cells.
            await foreach (var row in EnumerateJoinTreeRowsAsync(plan, statement, ReadInput, cancellationToken,
                (streamRoot ? SqlJoinRowMode.StreamRoot : SqlJoinRowMode.None) | (spillOwner is not null ? SqlJoinRowMode.AllowSpill : SqlJoinRowMode.None)).ConfigureAwait(false))
            {
                yield return row;
            }
            yield break;
        }
        if (plan.Steps.Count == 0)
        {
            var work = statement.Metrics.Analysis(plan);
            foreach (var row in ReadInput(0))
            {
                if (work is not null) { work.Candidates++; }
                yield return row;
            }
            yield break;
        }
        var accesses = new SqlJoinIndexPath?[plan.Steps.Count];
        var indexes = new object?[plan.Steps.Count];
        var paths = new string[plan.Steps.Count];
        for (int i = 0; i < plan.Steps.Count; i++)
        {
            var access = plan.Steps[i].Access;
            if (access is not null && TryResolveSeekTree(plan.Bindings[access.InnerBinding].Source.Table!, access.Index, out var index))
            {
                accesses[i] = access;
                indexes[i] = index;
            }
            paths[i] = plan.Steps[i].Hash is not null ? "join-hash"
                : accesses[i] is { } chosen ? $"join-seek:{chosen.Index.Name}" : "join-scan";
        }
        statement.Metrics.JoinAccessPaths = paths;
        if (accesses[^1] is { } last)
        {
            var fresh = plan.Bindings[last.InnerBinding];
            if (!CanContinue(plan, last)) { Array.Fill(sharedColumns, false, fresh.Offset, fresh.Source.Columns.Count); }
        }
        var buffered = new (List<object?[]>? Rows, SqlSelectMemory Memory)[plan.Steps.Count];
        var hashes = new SqlHashJoinTable?[plan.Steps.Count];
        var cursors = new IEnumerator<object?[]>?[plan.Steps.Count];
        var matched = new bool[plan.Steps.Count];
        var extended = new bool[plan.Steps.Count];
        var rows = new object?[plan.Steps.Count + 1][];
        try
        {
            foreach (var first in OpenKeptDriver(plan, statement, cancellationToken) is { } driver
                ? ReadKeptDriver(driver, ReadInput(plan.InnerBinding(0))) : ReadInput(plan.FirstBinding))
            {
                rows[0] = new object?[plan.Columns.Count];
                first.CopyTo(rows[0], plan.Bindings[plan.FirstBinding].Offset);
                // An explicit cursor stack keeps N inputs from becoming N recursive
                // MoveNext calls. Query text controls N independently of expression depth.
                int level = 0;
                while (level >= 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (level == plan.Steps.Count)
                    {
                        yield return rows[level];
                        level--;
                        continue;
                    }
                    if (extended[level])
                    {
                        extended[level] = false;
                        level--;
                        continue;
                    }
                    if (cursors[level] is null)
                    {
                        if (plan.Steps[level] is SqlBlockStep { Opens.Guard: { } guard } &&
                            !evaluator.Matches(guard, rows[level]))
                        {
                            cursors[level] = ((IEnumerable<object?[]>)Array.Empty<object?[]>()).GetEnumerator();
                            matched[level] = false;
                            continue;
                        }
                        if (derivedRows is Dictionary<SqlDerivedRelation, List<object?[]>> cache &&
                            plan.Bindings[plan.InnerBinding(level)].Source.Derived is SqlJoinOperand operand &&
                            !cache.ContainsKey(operand))
                        { await OpenJoinOperandAsync(operand, cache, statement, cancellationToken).ConfigureAwait(false); }
                    }
                    // Keep these locals out of the asynchronous cursor state.
                    int innerBinding = plan.InnerBinding(level);
                    var inner = plan.Bindings[innerBinding];
                    var outer = rows[level];
                    if (cursors[level] is null)
                    {
                        IEnumerable<object?[]> candidates;
                        if (hashes[level] is null && plan.Steps[level].Hash is not null &&
                            ReadKeptInner(plan, level, outer, statement, cancellationToken) is { } kept) { candidates = kept; }
                        else if (plan.Steps[level].Hash is { } hashKeys)
                        {
                            if (hashes[level] is null)
                            {
                                // Publish before reading: cancellation, decode and budget failures all
                                // release every reservation in the enclosing finally.
                                if (level != 0 && _definitions.StatementMemoryBudget >= 262144 &&
                                    _definitions.StatementMemoryBudget - statement.Metrics.HashMemoryBytes < SqlHashJoinTable.HeaderBytes &&
                                    statement.Metrics.RemainingHashMemory(_definitions.StatementMemoryBudget, SqlHashJoinTable.HeaderBytes) < SqlHashJoinTable.HeaderBytes &&
                                    CanSpillMixedJoinBuild(plan, spillOwner))
                                { SqlHashJoinTable.MoveLargest(hashes, level, spillOwner!, plan, cancellationToken); }
                                var table = new SqlHashJoinTable(hashKeys, statement.Metrics, _definitions.StatementMemoryBudget,
                                    evaluator: evaluator);
                                hashes[level] = table;
                                foreach (var item in ReadInput(innerBinding))
                                {
                                    var build = item;
                                    if (hashKeys.Computed)
                                    {
                                        build = new object?[plan.Columns.Count];
                                        item.CopyTo(build, inner.Offset);
                                        build = table.PrepareBuild(build);
                                    }
                                    try { table.AddPrepared(build, cancellationToken); }
                                    catch (SqlExecutionException error) when (CanSpillJoinBuild(plan, hashKeys, spillOwner, error))
                                    {
                                        if (statement.Metrics.IsStageResult || !CanSpillJoinRows(plan, spillOwner)) { SqlOperatorSpillRefusal.Record(statement.Metrics, error); }
                                        while (level > 0 && table.NeedsRoom(build, cancellationToken))
                                        {
                                            if (!SqlHashJoinTable.MoveLargest(hashes, level, spillOwner!, plan, cancellationToken))
                                            { break; }
                                        }
                                        table.Spill(spillOwner!, build, cancellationToken, error);
                                    }
                                }
                                if (statement.Metrics.IsAnalyzing)
                                { statement.Metrics.RecordHashSpillStatus(plan.Steps[level], table.IsSpilled); }
                            }
                            candidates = hashes[level]!.Probe(outer, cancellationToken,
                                hashKeys.OuterExpressions is null ? null : ProbeSpillOwner(plan, spillOwner), plan.Steps[level]);
                        }
                        else if (inner.Source.Derived?.Query is SqlRowScanPlan { StreamsRows: true })
                        { candidates = ReadInput(innerBinding); }
                        else if (accesses[level] is not { } access)
                        {
                            if (buffered[level].Rows is null && plan.Limit is not null && plan.OrderBy.Count == 0)
                            { candidates = ReadFirstPass(ReadInput(innerBinding), buffered, level, plan, cancellationToken); }
                            else
                            {
                                if (buffered[level].Rows is null || ReferenceEquals(buffered[level].Rows, _largeInner))
                                { KeepNestedLoopInner(ReadInput(innerBinding), ref buffered[level], rows[^1] is not null, plan, spillOwner, cancellationToken); }
                                candidates = ReferenceEquals(buffered[level].Rows, _unkeptInner) ? ReadInput(innerBinding)
                                    : ReadNestedLoopInner(buffered[level].Rows!, buffered[level].Memory, cancellationToken);
                            }
                        }
                        else if (indexes[level] is IndexLoop || CanContinue(plan, access))
                        {
                            var loop = indexes[level] as IndexLoop;
                            if (loop is null)
                            {
                                loop = new IndexLoop(this, inner.Source, access, (BTreeIndex)indexes[level]!, statement,
                                    cancellationToken, UniqueDriverKey(plan, access, level));
                                indexes[level] = loop;
                            }
                            var probe = loop.Probe(outer);
                            cursors[level] = plan.Inputs[innerBinding].Filter is null && !statement.Metrics.IsAnalyzing
                                ? probe : FilterInput(ProbeRows(probe), innerBinding).GetEnumerator();
                            matched[level] = false;
                            continue;
                        }
                        else
                        {
                            var values = JoinProbeValues(access, outer);
                            candidates = values is null ? [] : FilterInput(RowValues(SeekRows(inner.Source,
                                new SqlIndexSeekPath(access.Index, values), (BTreeIndex)indexes[level]!, statement, cancellationToken,
                                target: inner.IsTarget)), innerBinding);
                        }
                        cursors[level] = candidates.GetEnumerator();
                        matched[level] = false;
                    }
                    if (cursors[level]!.MoveNext())
                    {
                        statement.Metrics.RecordJoinCandidate();
                        var step = plan.Steps[level];
                        if (statement.Metrics.Analysis(step) is { } work) { work.Candidates++; }
                        var joined = (object?[])outer.Clone();
                        if (step.Hash is { Computed: true })
                        {
                            Array.Copy(cursors[level]!.Current, inner.Offset, joined, inner.Offset, inner.FrameWidth);
                        }
                        else { cursors[level]!.Current.CopyTo(joined, inner.Offset); }
                        if (inner.TracksPresence) { joined[inner.HiddenOrdinal] = 1L; }
                        await PrepareSubqueriesAsync(step.Residual, joined, statement, cancellationToken).ConfigureAwait(false);
                        // The step is read again, so that it takes no room in the state of this method.
                        step = plan.Steps[level];
                        if (evaluator.Matches(step.Residual, joined))
                        {
                            if (step is SqlBlockStep block)
                            {
                                if (!CompleteBlocks(block, level, joined, matched, evaluator)) { continue; }
                            }
                            else { matched[level] = true; }
                            rows[++level] = joined;
                        }
                    }
                    else
                    {
                        cursors[level]!.Dispose();
                        cursors[level] = null;
                        if (!matched[level] && plan.Steps[level].Kind == SqlJoinType.LeftOuter)
                        {
                            if (plan.Steps[level] is SqlBlockStep block)
                            {
                                // Interior steps require a match. The opening cursor alone
                                // can skip the range, using the frame from before the block.
                                if (block.Opens is not { } opening) { level--; continue; }
                                int end = level + opening.Width - 1;
                                if (!CompleteBlocks((SqlBlockStep)plan.Steps[end], end, outer, matched, evaluator, opening))
                                { level--; continue; }
                                Array.Fill(extended, true, level, opening.Width);
                                level = end;
                            }
                            else { extended[level] = true; }
                            rows[++level] = outer;
                        }
                        else { level--; }
                    }
                }
            }
        }
        finally
        {
            if (derivedRows is CorrelatedJoinRows cache) { ReleaseSelectMemory(ref cache.Bytes); cache.ClearOperands(); }
            foreach (var cursor in cursors) { cursor?.Dispose(); }
            for (int i = indexes.Length - 1; i >= 0; i--) { (indexes[i] as IndexLoop)?.Close(); }
            foreach (var hash in hashes) { hash?.Dispose(); }
            for (int index = 0; index < buffered.Length; index++)
            { buffered[index].Memory.Spool?.Dispose(); ReleaseSelectMemory(ref buffered[index].Memory); }
        }

        static IEnumerable<object?[]> ProbeRows(IEnumerator<object?[]> probe)
        {
            using (probe) { while (probe.MoveNext()) { yield return probe.Current; } }
        }

        IEnumerable<object?[]> ReadInput(int binding)
        {
            if (plan.Inputs[binding].Access is SqlEmptyPath) { return []; }
            if (binding == plan.FirstBinding && plan.Inputs[binding] is OpenDriver opened)
            { opened.Used = inputIndexes[binding] is not null || opened.Access is SqlGroupedScanPath; }
            var source = plan.Bindings[binding].Source;
            bool target = plan.Bindings[binding].IsTarget;
            var rows = inputIndexes[binding] is { } tree && plan.Inputs[binding].Access is SqlIndexSeekPath seek
                ? RowValues(SeekRows(source, seek, tree, statement, cancellationToken, target: target))
                : plan.Inputs[binding].Access is SqlSpatialPath spatial
                    ? RowValues(SpatialRows(source, spatial, statement, cancellationToken, target))
                    : plan.Inputs[binding].Access is SqlOuterSeekPath outer
                    ? RowValues(ReadOuterSeek(source, outer, _subqueryValues, statement, cancellationToken, target))
                    : plan.Inputs[binding].Access is SqlKeyedRowsPath keyed
                    ? RowValues(ReadKeyedRows(source, keyed, true, _subqueryValues, statement, cancellationToken, target))
                    : ReadRelation(source, statement, cancellationToken, derivedRows, target);
            if (binding == plan.FirstBinding && plan.Inputs[binding] is OpenDriver { Used: true } start &&
                Strategy(start.Access) is RunningRead progress) { rows = progress.Watch(rows); }
            return FilterInput(rows, binding);
        }

        IEnumerable<object?[]> FilterInput(IEnumerable<object?[]> candidates, int binding)
        {
            var filter = plan.Inputs.Count == 0 ? null : plan.Inputs[binding].Filter;
            // One scratch frame per enumeration, never one joined-row clone per rejected pair.
            // Filters retain the original bound ordinals, including merged USING expressions.
            var frame = filter is null ? null : new object?[plan.Columns.Count];
            var work = statement.Metrics.Analysis(plan.Bindings[binding]);
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (work is not null) { work.Candidates++; }
                if (frame is not null)
                {
                    candidate.CopyTo(frame, plan.Bindings[binding].Offset);
                    if (!inputEvaluator.Matches(filter, frame)) { continue; }
                }
                yield return candidate;
            }
        }
    }

    // Correlated operands are owned by one open cursor stack. Restarting
    // the join also releases that frame's charges and forgets its rows.
    private sealed class CorrelatedJoinRows : Dictionary<SqlDerivedRelation, List<object?[]>>
    {
        internal CorrelatedJoinRows() : base(ReferenceEqualityComparer.Instance) { }

        internal long Bytes;
        internal readonly List<SqlDerivedRelation> Opened = [];

        internal void ClearOperands()
        {
            foreach (var operand in Opened) { Remove(operand); }
            Opened.Clear();
        }
    }

    private static Dictionary<SqlDerivedRelation, List<object?[]>> DeferJoinOperand(
        Dictionary<SqlDerivedRelation, List<object?[]>>? cache, SqlDerivedRelation operand)
    {
        if (!operand.IsCorrelated || cache is CorrelatedJoinRows) { return cache ?? new(ReferenceEqualityComparer.Instance); }
        var result = new CorrelatedJoinRows();
        if (cache is not null) { foreach (var pair in cache) { result.Add(pair.Key, pair.Value); } }
        return result;
    }

    private static bool OptionalJoinOperand(SqlJoinPlan plan, SqlRelationBinding binding)
        => binding.Source.Derived is SqlJoinOperand { StoredInputs: true } &&
            plan.Tree is null && plan.AddingStep(SqlPlanner.InputOf(plan.Bindings, binding.Offset))
                is { Kind: not SqlJoinType.FullOuter };

    private async ValueTask OpenJoinOperandAsync(SqlJoinOperand operand,
        Dictionary<SqlDerivedRelation, List<object?[]>> cache, SqlStatementContext statement, CancellationToken token)
    {
        var paths = statement.Metrics.JoinAccessPaths;
        var rows = statement.Metrics.JoinedDmlStatement is null
            ? await MaterializeRelationAsync(operand, statement, token).ConfigureAwait(false)
            : await MaterializeDmlSourceAsync(operand, statement, token).ConfigureAwait(false);
        statement.Metrics.JoinAccessPaths = paths;
        if (operand.IsCorrelated && cache is CorrelatedJoinRows current)
        {
            current.Bytes += AdmitSelectRows(rows, token);
            current.Opened.Add(operand);
        }
        cache.Add(operand, rows);
    }

    // Several blocks can finish on one cursor. A nested extension has already
    // bypassed its own ON, but still has to satisfy every enclosing condition.
    private static bool CompleteBlocks(SqlBlockStep step, int level, object?[] row, bool[] matched,
        SqlExpressionEvaluator evaluator, SqlJoinBlock? extension = null)
    {
        if (step.Closes is null) { return true; }
        foreach (var block in step.Closes)
        {
            if (extension is not null)
            {
                if (!ReferenceEquals(extension, block)) { continue; }
                extension = null;
            }
            else
            {
                if (!evaluator.Matches(block.Check, row)) { return false; }
                matched[level - block.Width + 1] = true;
            }
            if (!evaluator.Matches(block.After, row)) { return false; }
        }
        return true;
    }

    /// <summary>Reads a bound source without giving virtual rows an object lock or index path.</summary>
    private IEnumerable<object?[]> ReadRelation(SqlRelationSource source, SqlStatementContext statement, CancellationToken cancellationToken,
        IReadOnlyDictionary<SqlDerivedRelation, List<object?[]>>? derivedRows, bool target = false)
        => source switch
        {
            { Table: not null } => RowValues(Scan(source, statement, cancellationToken, target: target)),
            { View: { } view } => ReadSystemRelation(view, statement, cancellationToken),
            { Derived: { Query: SqlRowScanPlan { StreamsRows: true } scan } function }
                => ScanFunction(scan, derivedRows![function][0], _subqueryValues, statement, cancellationToken),
            { Derived: { } derived } => SqlSpilledResultSet.ReadRelation(derivedRows![derived], statement.Metrics, _definitions.StatementMemoryBudget, cancellationToken),
            _ => throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.RelationSourceUnknown),
        };

    /// <summary>
    /// Converts exact numeric keys to the indexed storage type. A NULL, rounded
    /// or out-of-range value cannot satisfy the mandatory equality and has no
    /// matches; all other comparisons still run against the original joined row.
    /// </summary>
    private static object?[]? JoinProbeValues(SqlJoinIndexPath access, object?[] outer)
    {
        var values = new object?[access.OuterOrdinals.Count];
        for (int i = 0; i < values.Length; i++)
        {
            object? original = SqlLargeValue.Read(outer[access.OuterOrdinals[i]]);
            if (original is null)
            {
                return null;
            }

            if (ProbeValue(original, access.InnerColumns[i]) is not { } value)
            {
                return null;
            }
            values[i] = value;
        }
        return values;
    }

    /// <summary>
    /// Converts one probe value to the indexed storage type. Null means that no key equals it.
    /// </summary>
    private static object? ProbeValue(object original, SqlCatalogColumn column)
    {
        // The planner only compares character keys with character values under the index's
        // collation. A comparison is not an assignment: a longer string can compare equal
        // under that collation (for example an ignored combining accent), so probe it whole.
        if (original is string or SqlCharacter)
        {
            return original;
        }

        object? value;
        try
        {
            value = CoerceForColumn(original, column);
        }
        catch (DatabaseException)
        {
            return null;
        }

        return SqlExpressionEvaluator.Compare(original, value!) == 0 ? value : null;
    }
}
