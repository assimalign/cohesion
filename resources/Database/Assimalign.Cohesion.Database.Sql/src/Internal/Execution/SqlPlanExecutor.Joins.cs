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
        long derivedBytes = 0;
        List<object?[]>? matches = null;
        try
        {
            Dictionary<SqlDerivedRelation, List<object?[]>>? derivedRows = null;
            foreach (var binding in plan.Bindings)
            {
                if (plan.IsEmpty || binding.Source.Derived is not { } derived || derived is SqlLateralRelation) { continue; }
                var materialized = await PrepareJoinRelationAsync(derived, statement, cancellationToken).ConfigureAwait(false);
                if (derived.IsCorrelated && materialized.Count != 0 && statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget) is null)
                { derivedBytes += AdmitSelectRows(materialized, cancellationToken); }
                (derivedRows ??= new(ReferenceEqualityComparer.Instance))[derived] = materialized;
            }
            foreach (var table in TablesInLockOrder(plan.Bindings))
            {
                await statement.Coordinator.LockManager.AcquireAsync(statement.Transaction.Sequence,
                    LockResource.Object(table.ObjectId), LockMode.IntentShared, cancellationToken).ConfigureAwait(false);
                // Only read-only statements may use an immutable retired TRUNCATE owner.
                // INSERT sources and DML subqueries inherit the enclosing statement's check.
                if (_isDml || !_catalog.IsTruncatedTable(table)) { EnsureCurrentDefinition(table); }
            }
            // Require binding's image even when an empty outer input would skip virtual enumeration.
            if (plan.Bindings.Exists(binding => binding.Source.View is not null))
            {
                _ = statement.RequireCatalogSnapshot();
            }

            var sharedColumns = new bool[plan.Columns.Count];
            var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken, sharedColumns);
            var sourceOwner = spillOwner is not null && plan.OrderBy is not SqlDistinctOnOrdering && plan.OrderBy.Count > 0 && HasSequenceProjection(plan.Projections) && !OrderingUsesSequence(plan.Projections, plan.OrderByProjections?.Values)
                ? null : spillOwner;
            if (plan.Limit?.Count == 0 && HasStreamingFunction(plan)) { return MaterializeProjected(plan.Projections, []); }
            matches = new List<object?[]>();
            await foreach (var row in EnumerateJoinRowsAsync(plan, statement, sharedColumns, cancellationToken, derivedRows, spillOwner: spillOwner).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await PrepareSubqueriesAsync(plan.Where, row, statement, cancellationToken).ConfigureAwait(false);
                if (evaluator.Matches(plan.Where, row))
                {
                    if (statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget) is { } memory)
                    {
                        memory.Retain(row);
                        memory.Reserve(32);
                        matches.Add(row);
                    }
                    else if (RetainStagedSortSource(matches, row, ref matchBytes, plan.OrderBy,
                        sourceOwner, cancellationToken, hashInput: hashInput)) { matches.Add(row); }
                    if (plan.OrderBy.Count == 0 && !plan.IsDistinct && plan.Limit is { } limit &&
                        matches.Count - (plan.Offset?.Count ?? 0) >= limit.Count && HasStreamingFunction(plan)) { break; }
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

    // Shared with group input: retain derived materialization, lock, definition and snapshot order.
    private async ValueTask<(Dictionary<SqlDerivedRelation, List<object?[]>>? Rows, long Bytes)> PrepareJoinInputsAsync(SqlJoinPlan plan,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        long derivedBytes = 0;
        try
        {
            Dictionary<SqlDerivedRelation, List<object?[]>>? derivedRows = null;
            foreach (var binding in plan.Bindings)
            {
                if (plan.IsEmpty || binding.Source.Derived is not { } derived || derived is SqlLateralRelation) { continue; }
                var materialized = await PrepareJoinRelationAsync(derived, statement, cancellationToken).ConfigureAwait(false);
                if (derived.IsCorrelated) { derivedBytes += AdmitSelectRows(materialized, cancellationToken); }
                (derivedRows ??= new(ReferenceEqualityComparer.Instance))[derived] = materialized;
            }
            foreach (var table in TablesInLockOrder(plan.Bindings))
            {
                var resource = LockResource.Object(table.ObjectId);
                await (plan is SqlLockJoinPlan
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
        (int Binding, IReadOnlyList<object?[]> Rows)? dmlTarget = null, bool streamRoot = false, SqlDatabaseSession? spillOwner = null)
    {
        plan = CheckDerivedText(plan, statement, derivedRows, cancellationToken);
        return CanStartAgain(plan)
            ? EnumerateJoinRowsWithRestartAsync(plan, statement, sharedColumns, cancellationToken, derivedRows, dmlTarget, streamRoot, spillOwner)
            : EnumerateJoinPlanRowsAsync(plan, statement, sharedColumns, cancellationToken, derivedRows, dmlTarget, streamRoot, spillOwner);
    }

    private async IAsyncEnumerable<object?[]> EnumerateJoinPlanRowsAsync(SqlJoinPlan plan, SqlStatementContext statement,
        bool[] sharedColumns, [EnumeratorCancellation] CancellationToken cancellationToken,
        IReadOnlyDictionary<SqlDerivedRelation, List<object?[]>>? derivedRows,
        (int Binding, IReadOnlyList<object?[]> Rows)? dmlTarget, bool streamRoot, SqlDatabaseSession? spillOwner)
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
            if (i != plan.FirstBinding && plan.Tree is null && plan.Steps.Count > 1 &&
                seek.Cost?.Estimate is { IsComplete: true, Count: 0 } &&
                (i == 0 || plan is SqlSearchedJoinPlan || plan.Steps[i - 1].Kind != SqlJoinType.LeftOuter))
            {
                using var check = SeekRows(plan.Bindings[i].Source.Table!, seek, tree, statement, cancellationToken).GetEnumerator();
                if (!check.MoveNext()) { yield break; }
            }
        }
        RecordJoinSpillPolicies(plan, statement.Metrics, spillOwner);
        if (plan.Tree is not null)
        {
            // All tree inputs may be reused by a parent; delivery detaches selected cells.
            await foreach (var row in EnumerateJoinTreeRowsAsync(plan, statement, ReadInput, cancellationToken, dmlTarget?.Binding,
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
        var indexes = new BTreeIndex?[plan.Steps.Count];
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
            Array.Fill(sharedColumns, false, fresh.Offset, fresh.Source.Columns.Count);
        }
        bool reversed = plan is not SqlSearchedJoinPlan && plan.FirstBinding == 1;
        var buffered = new (List<object?[]>? Rows, SqlSelectMemory Memory)[plan.Steps.Count];
        var hashes = new SqlHashJoinTable?[plan.Steps.Count];
        var cursors = new IEnumerator<object?[]>?[plan.Steps.Count];
        var matched = new bool[plan.Steps.Count];
        var extended = new bool[plan.Steps.Count];
        var rows = new object?[plan.Steps.Count + 1][];
        try
        {
            foreach (var first in dmlTarget is null && OpenKeptDriver(plan, statement, cancellationToken) is { } driver
                ? ReadKeptDriver(driver, ReadInput(InnerBinding(plan, 0))) : ReadInput(plan.FirstBinding))
            {
                rows[0] = new object?[plan.Columns.Count + (dmlTarget is null ? 0 : 1)];
                first.CopyTo(rows[0], plan.Bindings[plan.FirstBinding].Offset);
                if (dmlTarget?.Binding == plan.FirstBinding) { rows[0][^1] = first; }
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
                    int innerBinding = level == 0 && reversed ? 0 : plan.Steps[level].Binding;
                    var inner = plan.Bindings[innerBinding];
                    var outer = rows[level];
                    if (cursors[level] is null)
                    {
                        IEnumerable<object?[]> candidates;
                        if (hashes[level] is null && plan.Steps[level].Hash is not null && dmlTarget is null &&
                            ReadKeptInner(plan, level, outer, statement, cancellationToken) is { } kept) { candidates = kept; }
                        else if (plan.Steps[level].Hash is { } hashKeys)
                        {
                            if (hashes[level] is null)
                            {
                                // Publish before reading: cancellation, decode and budget failures all
                                // release every reservation in the enclosing finally.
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
                            if (buffered[level].Rows is null)
                            {
                                var buffer = new List<object?[]>();
                                buffered[level].Rows = buffer;
                                foreach (var item in ReadInput(innerBinding))
                                {
                                    if (statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget) is { } memory)
                                    {
                                        memory.Retain(item);
                                        memory.Reserve(32); // list storage, including growth
                                        buffer.Add(item);
                                    }
                                    else { RetainNestedLoopInner(buffer, item, ref buffered[level].Memory, plan, spillOwner, cancellationToken); }
                                }
                                (buffered[level].Memory.Spool as SqlJoinInnerSpool)?.Seal(cancellationToken);
                                SqlRowCollector.ObserveBuffer?.Invoke("join-inner", buffer);
                            }
                            candidates = ReadNestedLoopInner(buffered[level].Rows!, buffered[level].Memory, cancellationToken);
                        }
                        else
                        {
                            var values = JoinProbeValues(access, outer);
                            candidates = values is null ? [] : FilterInput(RowValues(SeekRows(inner.Source.Table!,
                                new SqlIndexSeekPath(access.Index, values), indexes[level]!, statement, cancellationToken)), innerBinding);
                        }
                        cursors[level] = candidates.GetEnumerator();
                        matched[level] = false;
                    }
                    if (cursors[level]!.MoveNext())
                    {
                        statement.Metrics.RecordJoinCandidate();
                        if (statement.Metrics.Analysis(plan.Steps[level]) is { } work) { work.Candidates++; }
                        var joined = (object?[])outer.Clone();
                        if (plan.Steps[level].Hash is { Computed: true })
                        {
                            Array.Copy(cursors[level]!.Current, inner.Offset, joined, inner.Offset, inner.Source.Columns.Count);
                        }
                        else { cursors[level]!.Current.CopyTo(joined, inner.Offset); }
                        if (dmlTarget?.Binding == innerBinding) { joined[^1] = cursors[level]!.Current; }
                        await PrepareSubqueriesAsync(plan.Steps[level].Residual, joined, statement, cancellationToken).ConfigureAwait(false);
                        if (evaluator.Matches(plan.Steps[level].Residual, joined))
                        {
                            matched[level] = true;
                            rows[++level] = joined;
                        }
                    }
                    else
                    {
                        cursors[level]!.Dispose();
                        cursors[level] = null;
                        if (!matched[level] && plan.Steps[level].Kind == SqlJoinType.LeftOuter)
                        {
                            extended[level] = true;
                            rows[++level] = outer;
                        }
                        else { level--; }
                    }
                }
            }
        }
        finally
        {
            foreach (var cursor in cursors) { cursor?.Dispose(); }
            foreach (var hash in hashes) { hash?.Dispose(); }
            for (int index = 0; index < buffered.Length; index++)
            { buffered[index].Memory.Spool?.Dispose(); ReleaseSelectMemory(ref buffered[index].Memory); }
        }

        IEnumerable<object?[]> ReadInput(int binding)
        {
            // Joined DML already applied this binding's pushed filter before retaining identities.
            if (dmlTarget?.Binding == binding) { return dmlTarget.Value.Rows; }
            if (plan.Inputs[binding].Access is SqlEmptyPath) { return []; }
            var source = plan.Bindings[binding].Source;
            if (plan is SqlLockJoinPlan locking && locking.Slots[binding] >= 0)
            {
                return ReadMarkedRows(source.Table!, plan.Inputs[binding].Access, statement, cancellationToken);
            }
            var rows = inputIndexes[binding] is { } tree && plan.Inputs[binding].Access is SqlIndexSeekPath seek
                ? RowValues(SeekRows(source.Table!, seek, tree, statement, cancellationToken))
                : plan.Inputs[binding].Access is SqlSpatialPath spatial
                    ? RowValues(SpatialRows(source.Table!, spatial, statement, cancellationToken))
                    : plan.Inputs[binding].Access is SqlOuterSeekPath outer
                    ? RowValues(ReadOuterSeek(source.Table!, outer, _subqueryValues, statement, cancellationToken))
                    : plan.Inputs[binding].Access is SqlKeyedRowsPath keyed
                    ? RowValues(ReadKeyedRows(source.Table!, keyed, true, _subqueryValues, statement, cancellationToken))
                    : plan.Inputs[binding].Access is SqlJoinKeysPath keys
                    ? RowValues(JoinKeyRows(source.Table!, keys, statement, cancellationToken))
                    : ReadRelation(source, statement, cancellationToken, derivedRows);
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

    /// <summary>Reads a bound source without giving virtual rows an object lock or index path.</summary>
    private IEnumerable<object?[]> ReadRelation(SqlRelationSource source, SqlStatementContext statement, CancellationToken cancellationToken,
        IReadOnlyDictionary<SqlDerivedRelation, List<object?[]>>? derivedRows)
        => source switch
        {
            { Table: { } table } => RowValues(Scan(table, statement, cancellationToken)),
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
