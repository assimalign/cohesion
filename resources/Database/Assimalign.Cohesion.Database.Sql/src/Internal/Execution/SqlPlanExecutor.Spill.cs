using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // A directly executed plan and a session root use the same gate. Nested
    // dispatchers and function executors inherit the enclosing decision.
    private void InstallStatementUsage(SqlPlan plan)
    {
        if (ValueSpillMode != SqlValueSpillMode.Unbound) { return; }
        _expressionFlags = (byte)(_expressionFlags | ((byte)plan.ValueSpillMode << 1));
    }

    // The statement session owns permission, including retained nested SELECT bodies.
    // Unsupported operator owners keep their dispatcher and their existing ledger.
    internal Task<DatabaseResult> ExecuteRootAsync(SqlPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlDatabaseSession? spillOwner, Location? location = null)
    {
        InstallStatementUsage(plan);
        if ((_expressionFlags & functionStatement) != 0)
        { return ExecuteFunctionStatementAsync(plan, statement, cancellationToken, spillOwner, location); }
        // Expressions and spill workspace share one budget, so the scope of the expressions opens first.
        if (spillOwner?.Database.Engine.TempSpace is not null && !SqlJsonPathExecution.IsStatement(statement.Metrics)
            && (plan is SqlCreateTableAsPlan || StatementInput(plan) is SqlRelationPlan) && PlanUsesJson(plan, cancellationToken))
        { return ExecuteJsonRootAsync(plan, statement, cancellationToken, spillOwner, location); }
        return spillOwner is not null && StatementInput(plan) is SqlInsertSelectPlan
            ? ExecuteAsync(plan, statement.WithSession(spillOwner).WithoutSession(), cancellationToken)
            : plan is SqlCreateTableAsPlan && spillOwner?.Database.Engine.TempSpace is not null && !plan.ContainsRecursion
            ? ExecuteSpillRootAsync(plan, statement, cancellationToken, spillOwner, location)
            : CanExecuteSpillSelect(plan, spillOwner)
                ? ExecuteSpillRootAsync(plan, statement, cancellationToken, spillOwner!, location)
                : spillOwner?.Database.Engine.TempSpace is not null && (SpillsPlaces(plan) || StatementInput(plan) is SqlMergePlan or SqlLockRowsPlan ||
                    ValueSpillMode == SqlValueSpillMode.ValueRunsAndIndexedPartitions &&
                    (plan is SqlSubqueryPlan or SqlCorrelatedSubqueryPlan || plan.ContainsRecursion &&
                     StatementInput(plan) is SqlRelationPlan))
                    ? ExecuteIndexedRootAsync(plan, statement.WithSession(spillOwner), cancellationToken, location)
                    : ExecuteAsync(plan, statement, cancellationToken);
    }

    private async Task<DatabaseResult> ExecuteJsonRootAsync(SqlPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlDatabaseSession spillOwner, Location? location)
    {
        using var work = SqlJsonPathExecution.ForStatement(statement.Metrics, _definitions.StatementMemoryBudget, cancellationToken);
        work.Enter();
        return await ExecuteRootAsync(plan, statement, cancellationToken, spillOwner, location).ConfigureAwait(false);
    }

    private Task<DatabaseResult> ExecuteIndexedRootAsync(SqlPlan plan, SqlStatementContext statement, CancellationToken token, Location? location)
    {
        bool root = _metrics is null;
        // A recursive query and the join of a locking read use files. In a query that refers to
        // an outer row only IN (SELECT ...) does, and it sets its share aside itself.
        if (plan.ContainsRecursion || StatementInput(plan) is SqlLockRowsPlan) { SqlJsonPathExecution.SetAside(statement.Metrics, statement.Session!); }
        var task = ExecuteAsync(plan, statement.WithoutSession(), token);
        if (!root) { return task; }
        if (task.IsCompletedSuccessfully)
        {
            CloseJoinTemp(statement.Metrics, task.Result, location);
            return task;
        }
        return CompleteAsync(task, statement.Metrics, location);

        static async Task<DatabaseResult> CompleteAsync(Task<DatabaseResult> pending, SqlStatementMetrics metrics, Location? location)
        {
            DatabaseResult result;
            try { result = await pending.ConfigureAwait(false); }
            catch (System.Exception failure)
            {
                if (SqlOperatorSpillRefusal.RowFailure(metrics, failure) is { } rowFailure)
                {
                    CloseJoinTemp(metrics, rowFailure, location);
                    throw rowFailure.At(location);
                }
                if (SqlOperatorSpillRefusal.For(metrics) is { } refusal && !ReferenceEquals(refusal, failure) &&
                    (SqlOperatorSpillRefusal.IsTemporary(metrics, failure) ||
                        failure is SqlExecutionException sql && SqlWindowInputSpool.IsMemoryRefusal(sql)))
                {
                    refusal.Data[nameof(SqlOperatorSpillRefusal)] = failure;
                    CloseJoinTemp(metrics, refusal, location);
                    throw refusal.At(location);
                }
                CloseJoinTemp(metrics, failure, location);
                throw;
            }
            CloseJoinTemp(metrics, result, location);
            return result;
        }
    }

    private bool CanExecuteSpillSelect(SqlPlan plan, SqlDatabaseSession? spillOwner)
        => spillOwner?.Database.Engine.TempSpace is not null && CanPipelineSource && RecursiveState is null
            && _subqueryValues is not { HasCorrelatedQueries: true }
            && plan is SqlDistinctOnPlan or SqlSelectPlan or SqlJoinPlan or SqlGroupPlan or SqlSystemViewPlan or SqlConstantPlan or SqlWithPlan or SqlSubqueryPlan or SqlWindowAggregatePlan or SqlSetOperationPlan
            && StatementInput(plan) is SqlRelationPlan and not SqlLockRowsPlan
            && plan is not SqlGroupingSetsPlan && !plan.ContainsRecursion
            && (plan is not SqlSubqueryPlan subquery || !subquery.Queries.Exists(query => query.IsCorrelated || query.IsDeferred))
            && (plan is not SqlWindowAggregatePlan || !_definitions.ForceSelectRetentionBasePath && CanSpillValues)
            && (plan is not SqlSetOperationPlan set || CanSpillSetOperation(set));

    private Task<DatabaseResult> ExecuteSpillWindowInputAsync(SqlPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlDatabaseSession spillOwner)
        => RecursiveConsumer == recursiveWindowInput
            ? ExecuteAsync(plan, statement.WithoutSession(), cancellationToken)
            : ExecuteSpillRootAsync(plan, statement, cancellationToken, spillOwner, null);

    private async Task<DatabaseResult> ExecuteSpillRootAsync(SqlPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlDatabaseSession spillOwner, Location? location, SqlGroupPlan? hashInput = null)
    {
        statement = statement.WithSession(spillOwner);
        bool statementRoot = _metrics is null;
        var metrics = statement.Metrics;
        var frame = metrics.IsAnalyzing ? metrics.BeginAnalysisFrame() : null;
        try
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            _metrics = metrics; ContainsLike |= plan.ContainsLike;
            SqlJsonPathExecution.SetAside(metrics, spillOwner);
            var initialized = InitializeWindow(plan, cancellationToken);
            DatabaseResult result;
            if (EmptyWindow(initialized, cancellationToken) is { } empty)
            {
                // EXPLAIN records permission even when no hash is built.
                if (metrics.IsAnalyzing && StatementInput(initialized) is SqlJoinPlan skipped)
                { RecordJoinSpillPolicies(skipped, metrics, spillOwner); }
                result = empty;
            }
            else if (TrialOf(initialized) is { } trial)
            { result = await ExecuteReadTrialAsync(initialized, trial, statement, cancellationToken, spillOwner).ConfigureAwait(false); }
            else if (initialized is SqlWithPlan with)
            {
                foreach (var relation in with.Relations) { await MaterializeRelationAsync(relation, statement, cancellationToken).ConfigureAwait(false); }
                result = await ExecuteRootAsync(with.Input, statement, cancellationToken, spillOwner, location).ConfigureAwait(false);
            }
            else
            {
                result = initialized switch
                {
                    SqlPlan stage when stage is SqlDistinctOnPlan or SqlCreateTableAsPlan or SqlWindowAggregatePlan or SqlSetOperationPlan => await ExecuteSpillStageAsync(stage, statement, cancellationToken, spillOwner).ConfigureAwait(false),
                    SqlSelectPlan scan when scan.IsDistinct && Strategy(scan.Access)?.Slots is not null
                        => await OrderedCorrelatedScanAsync(scan, statement, cancellationToken, spillOwner).ConfigureAwait(false),
                    SqlSelectPlan scan => ExecuteSelect(scan, statement, cancellationToken, null, plan, spillOwner, hashInput),
                    SqlSystemViewPlan view => ExecuteSystemView(view, statement, cancellationToken, plan, spillOwner, hashInput),
                    SqlConstantPlan constant => ExecuteRootConstant(constant, plan, cancellationToken, spillOwner),
                    SqlGroupPlan group => await ExecuteGroupAsync(group, statement, cancellationToken, (SqlGroupPlan)plan, spillOwner).ConfigureAwait(false),
                    SqlSubqueryPlan subquery => await ExecuteRootSubqueriesAsync(subquery.Input, subquery.Queries, subquery.Deferred, statement, cancellationToken, spillOwner, location).ConfigureAwait(false),
                    SqlJoinPlan join => await (DriverStrategy(join) is not null
                        ? ExecuteOrderedJoinAsync(join, null, statement, cancellationToken, spillOwner)
                        : CanPipelineJoinOutput((SqlJoinPlan)plan)
                        ? ExecutePipelinedJoinAsync(join, statement, cancellationToken, spillOwner: spillOwner, hashInput: hashInput).AsTask()
                        : ExecuteJoinAsync(join, statement, cancellationToken, spillOwner, hashInput)).ConfigureAwait(false),
                    _ => await ExecuteAsync(plan, statement, cancellationToken).ConfigureAwait(false),
                };
            }
            if (frame is not null)
            {
                if (plan is SqlSelectPlan) { metrics.Analysis(plan)!.Candidates += metrics.RecordsExamined - frame.StartRecords - frame.ChildRecords; }
                else if (plan is SqlJoinPlan { Steps.Count: > 0 }) { metrics.Analysis(plan)!.Candidates += metrics.JoinCandidatePairs - frame.StartPairs - frame.ChildPairs; }
            }
            if (result is SqlSpilledResultSet spilled) { spilled.Location = location; }
            if (statementRoot) { CloseJoinTemp(metrics, result, location); }
            return result;
        }
        catch (System.Exception exception)
        {
            var failure = TranslateSpillFailure(metrics, exception, location);
            if (statementRoot) { CloseJoinTemp(metrics, failure, location); }
            if (!ReferenceEquals(failure, exception)) { throw failure; }
            throw;
        }
        finally
        {
            if (frame is not null) { metrics.EndAnalysisFrame(frame); }
            if (statementRoot && _materializedRelations is { } relations) { ReleaseRelations(relations); }
            if (statementRoot && _subqueryValues is null) { metrics.Spill?.Kept?.Dispose(); }
        }
    }

    // A lazy INSERT source can encounter the same temp failures outside a SELECT root.
    private System.Exception TranslateSpillFailure(SqlStatementMetrics metrics, System.Exception failure, Location? location)
    {
        if (SqlOperatorSpillRefusal.For(metrics) is null)
        {
            if (failure is StorageTempException temporary) { return SqlSpilledResultSet.Translate(temporary, location); }
            if (failure is SqlExecutionException damage && damage.Diagnostics[0].Code == StorageTempException.DamageCode)
            { return damage.At(location); }
        }
        else if (SqlOperatorSpillRefusal.IsTemporary(metrics, failure))
        {
            return SqlOperatorSpillRefusal.Preserve(metrics, failure, _definitions.StatementMemoryBudget).At(location);
        }
        SqlOperatorSpillRefusal.AttachCleanup(metrics, failure);
        return IsJoinTempCleanupFailure(failure)
            ? SqlSpilledResultSet.TranslateCleanup((System.AggregateException)failure, location) : failure;
    }

    // Keep one awaited stage arm: fitting roots retain the base async layout.
    // Stage kinds have an explicit owner; the default dispatcher would recurse for
    // an admitted window or set plan.
    private Task<DatabaseResult> ExecuteSpillStageAsync(SqlPlan plan, SqlStatementContext statement,
        CancellationToken token, SqlDatabaseSession owner)
        => plan is SqlDistinctOnPlan distinctOn
            ? ExecuteDistinctOnAsync(distinctOn, statement, token, owner)
            // A numeric SQL function permits value runs in the input even
            // when its implicit partition requires an in-memory window.
            : plan is SqlWindowAggregatePlan window ? ExecuteWindowAggregateAsync(window, statement, token,
                CanSpillWindow(window) ? owner : null)
            : plan is SqlSetOperationPlan set ? ExecuteSetOperationAsync(set, statement, token)
            : ExecuteCreateTableAsAsync((SqlCreateTableAsPlan)plan, statement, token, owner);

    private DatabaseResult ExecuteRootConstant(SqlConstantPlan constant, SqlPlan plan, CancellationToken token, SqlDatabaseSession owner)
    {
        var evaluator = ExecutionEvaluator(_subqueryValues, token);
        return MaterializeSelect(evaluator.Matches(constant.Where, []) ? [System.Array.Empty<object?>()] : [],
            constant.Projections, constant.OrderBy, constant.Limit, constant.Offset, constant.IsDistinct,
            evaluator, constant.OrderByProjections, token, incrementalDistinct: CanPipelinePlainDistinct(plan), spillOwner: owner);
    }

    private async Task<DatabaseResult> ExecuteRootSubqueriesAsync(SqlPlan input, IReadOnlyList<SqlSubqueryBinding> queries,
        SqlDeferredAccess? access, SqlStatementContext statement, CancellationToken token, SqlDatabaseSession owner, Location? location)
    {
        // Each child owns its internal result while its scalar or set slot is built.
        var parent = _subqueryValues;
        var frame = SqlSubqueryValues.WithMemory(parent, queries[0].ScopeId, queries, false, statement.Metrics, _definitions.StatementMemoryBudget);
        _subqueryValues = frame;
        try
        {
            input = await PrepareSubqueryInputAsync(input, frame, queries, access, statement, true, token).ConfigureAwait(false);
            return await ExecuteRootAsync(input, statement, token, owner, location).ConfigureAwait(false);
        }
        finally { frame.ClearCorrelated(RecursiveState?.Memory); frame.ReleaseMemory(RecursiveState?.Memory); _subqueryValues = parent; }
    }

    private DatabaseResult FinishCollected(SqlRowCollector collector, IReadOnlyList<SqlProjection> projections,
        SqlRowCount? limit, SqlRowCount? offset, bool isDistinct, SqlExpressionEvaluator evaluator,
        CancellationToken cancellationToken, Collation[]? projectionCollations = null, bool resolveEmptyCollations = true,
        SqlDatabaseSession? spillOwner = null)
    {
        if (collector.HasWindowInput)
        { return collector.TakeWindowInput(((DatabaseResultSet)MaterializeProjected(projections, [])).Columns)!; }
        if (!collector.HasSpilled)
        {
            return FinishSelect(collector.Finish(resolveEmptyCollations), projections, limit, offset, isDistinct, evaluator,
                cancellationToken, projectionCollations, spillOwner: spillOwner);
        }
        var columns = ((DatabaseResultSet)MaterializeProjected(projections, [])).Columns;
        var result = collector.TakeSpilled(columns, offset?.Count ?? 0, limit?.Count ?? -1);
        try
        {
            if (isDistinct)
            {
                result.Deduplicate(new GroupKeyComparer(projectionCollations ?? ProjectionCollations(projections, evaluator)),
                    _metrics!, _definitions.StatementMemoryBudget, cancellationToken, ordered: collector.HasOrderBy);
            }
            result.CaptureMetrics(_metrics!);
            return (DatabaseResult)result;
        }
        catch (System.Exception exception) { result.DisposeAfterFailure(exception); throw; }
    }

    // The rows fit, but not beside the set that finds the equal ones. They move to a file in
    // their order. The pass over that file can sort its keys in files as well.
    private DatabaseResult DeduplicateInFile(List<object?[]> rows, IReadOnlyList<SqlProjection> projections,
        SqlRowCount? limit, SqlRowCount? offset, SqlExpressionEvaluator evaluator, Collation[]? collations,
        ref long retainedBytes, SqlDatabaseSession owner, CancellationToken token)
    {
        var result = SqlOutputSpool.SpillMaterialized((SqlMaterializedResultSet)MaterializeProjected(projections, rows), _metrics!,
            _definitions.StatementMemoryBudget, owner, ref retainedBytes, token, offset?.Count ?? 0, limit?.Count ?? -1);
        try
        {
            result.Deduplicate(new GroupKeyComparer(collations ?? ProjectionCollations(projections, evaluator)),
                _metrics!, _definitions.StatementMemoryBudget, token);
            result.CaptureMetrics(_metrics!);
            return result;
        }
        catch (System.Exception failure) { result.DisposeAfterFailure(failure); throw; }
    }

    // Callers keep their fitting return free of a compiler-generated evaluator closure:
    // a captured lambda there allocates even when the spill branch is not taken.
    private static Collation[] ProjectionCollations(IReadOnlyList<SqlProjection> projections, SqlExpressionEvaluator evaluator)
    {
        var collations = new Collation[projections.Count];
        for (int i = 0; i < collations.Length; i++) { collations[i] = projections[i].Collation.Resolve(evaluator.SubqueryValues); }
        return collations;
    }

    private bool RetainStagedSortSource(List<object?[]> rows, object?[] row, ref SqlSelectMemory memory,
        IReadOnlyList<SqlBoundOrdering> orderBy, SqlDatabaseSession? owner, CancellationToken token, SqlGroupPlan? hashInput = null,
        bool sequential = false, long waiting = 0,
        [CallerMemberName] string retentionOwner = "", [CallerArgumentExpression(nameof(memory))] string buffer = "")
    {
        if (owner is not null && hashInput is null && memory.Spool is SqlOutputSpool output) { output.Append(row, token); return false; }
        if (owner is not null && (hashInput is null || rows.Count == 0) && memory.Spool is SqlStagedSortSource source) { source.Append(row, token); return false; }
        try { RetainSelectRow(ref memory, row, owner: retentionOwner, buffer: buffer); return true; }
        catch (SqlExecutionException exception) when (exception.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
        {
            if (hashInput is null && orderBy.Count == 0 && owner?.Database.Engine.TempSpace is not null)
            {
                SqlOperatorSpillRefusal.RecordOutputHandoff(_metrics!, exception);
                SqlOutputSpool.Add(rows, row, ref memory, _metrics!, _definitions.StatementMemoryBudget, owner, token); return false;
            }
            if (hashInput is not null ? !CanSpillHashGroup(hashInput, owner)
                : owner is null || orderBy.Count == 0 || orderBy.Exists(order => !order.Collation.IsFixed)) { throw; }
            SqlOperatorSpillRefusal.RecordOutputHandoff(_metrics!, exception);
            SqlStagedSortSource.Add(rows, row, ref memory, _metrics!, _definitions.StatementMemoryBudget, owner!, token, sequential, waiting);
            return false;
        }
    }

    private static bool TryFileKey(SqlByteOrder? order, object?[] keys, SqlTempSortKeyCodec.Column[] columns,
        byte[] families, out System.ReadOnlyMemory<byte> key)
    {
        if (order is null)
        {
            bool success = SqlTempSortKeyCodec.TryEncode(keys, columns, families, out var encoded);
            key = encoded;
            return success;
        }
        bool ok = order.Encode(keys);
        key = order.Pending;
        return ok;
    }

    private DatabaseResult MaterializeStagedSort(SqlStagedSortSource source, IReadOnlyList<SqlProjection> projections,
        IReadOnlyList<SqlBoundOrdering> orderBy, SqlRowCount? limit, SqlRowCount? offset, bool distinct,
        SqlExpressionEvaluator evaluator, IReadOnlyDictionary<SqlExpression, int>? outputSlots,
        CancellationToken token, bool deferProjection)
    {
        source.Seal(token);
        long budget = _definitions.StatementMemoryBudget;
        System.Diagnostics.Debug.Assert(SqlHashSpillMetrics.For(_metrics!)?.HasOptionalArenas != true);
        long grant = System.Math.Min(int.MaxValue, budget - _metrics!.HashMemoryBytes - source.ReadReservation);
        int bound = SqlTempSort.Bound(grant);
        if (grant < 65536 || bound < 16) { throw SqlExecutionException.StatementMemoryBudget(budget); }
        var bytes = !_catalog.ForceValueSortForTest && RecursiveState is null && SqlByteOrder.CanEncode(orderBy)
            ? new SqlByteOrder(orderBy, static _ => { }, static _ => { }, token) : null;
        bytes?.PrepareSpill();
        var columns = bytes is not null ? [] : orderBy.MapToArray(order => new SqlTempSortKeyCodec.Column(order.IsDescending, order.NullsFirst,
            order.Collation.Resolve(evaluator.SubqueryValues)));
        var families = new byte[columns.Length];
        long maximumDecodedRowBytes = 0;
        StorageTempSortReader reader;
        StorageTempSorter? sorter = null;
        System.Exception? sortFailure = null;
        _metrics.ReservePlainSelectMemory(grant, budget);
        try
        {
            sorter = StorageTempSorter.Create(source.Statement, grant, bound, 64);
            SqlRowCollector.ObserveSpill?.Invoke("staged-sort");
            var keys = bytes?.Keys ?? new object?[orderBy.Count];
            foreach (var row in source.Read(token))
            {
                var output = deferProjection ? row : ProjectRow(row, projections, evaluator, token);
                var ordered = row;
                if (outputSlots is { Count: > 0 })
                {
                    ordered = new object?[row.Length + output.Length]; row.CopyTo(ordered, 0); output.CopyTo(ordered, row.Length);
                }
                for (int i = 0; i < keys.Length; i++) { token.ThrowIfCancellationRequested(); keys[i] = evaluator.Evaluate(orderBy[i].Key, ordered); }
                if (orderBy is SqlDistinctOnOrdering distinctOn) { distinctOn.CaptureKeys(output, keys); }
                if (!TryFileKey(bytes, keys, columns, families, out var key)
                    || !SqlTempRowCodec.TryGetSpillLength(output, _metrics, budget, out _)
                    || !SqlTempRowCodec.TryEncode(output, _metrics, out var value))
                { throw SqlExecutionException.StatementMemoryBudget(budget); }
                maximumDecodedRowBytes = System.Math.Max(maximumDecodedRowBytes, SqlTempRowCodec.DecodedBytes(output));
                SqlTempSort.Append(source.Statement, ref sorter, ref bound, key.Span, value, budget, token);
            }
            reader = sorter.Complete(token);
            SqlSortSpillMetrics.Record(_metrics, source.Statement, sorter);
        }
        catch (StorageTempException exception) { sortFailure = SqlSpilledResultSet.Translate(exception); throw sortFailure; }
        catch (System.AggregateException exception) { sortFailure = SqlSpilledResultSet.TranslateCleanup(exception); throw sortFailure; }
        catch (System.Exception exception) { sortFailure = exception; throw; }
        finally
        {
            try
            {
                try { sorter?.Dispose(); }
                catch (System.AggregateException cleanup)
                {
                    var failure = SqlSpilledResultSet.TranslateCleanup(cleanup);
                    if (sortFailure is null) { throw failure; }
                    sortFailure.Data[nameof(StorageTempSorter)] = failure;
                }
            }
            finally { _metrics.ReleasePlainSelectMemory(grant); }
        }
        source.Transfer();
        SqlSpilledResultSet result;
        try
        { result = new SqlSpilledResultSet(((DatabaseResultSet)MaterializeProjected(projections, [])).Columns,
            source.Statement, reader, offset?.Count ?? 0, limit?.Count ?? -1, source.Owner, grant, maximumDecodedRowBytes,
            _metrics.LargeValueSources, ownsStatement: !source.SharedStatement, stageResult: _metrics!.IsStageResult, internalResult: _metrics.IsInternalResult); }
        catch (System.Exception exception) { if (!source.SharedStatement) { SqlSpilledResultSet.ReleaseAfterFailure(source.Statement, exception); } throw; }
        try
        {
            if (deferProjection) { result.Transform(row => ProjectRow(row, projections, evaluator, token), _metrics, budget, token); }
            if (distinct) { result.Deduplicate(new GroupKeyComparer(projections.MapToArray(p => p.Collation.Resolve(evaluator.SubqueryValues))), _metrics, budget, token); }
            result.CaptureMetrics(_metrics);
            return (DatabaseResult)result;
        }
        catch (System.Exception exception) { result.DisposeAfterFailure(exception); throw; }
    }

    private DatabaseResult FinishStagedOutput(SqlStagedSortSource source, IReadOnlyList<SqlProjection> projections,
        SqlRowCount? limit, SqlRowCount? offset, bool distinct, SqlExpressionEvaluator evaluator, CancellationToken token)
    {
        source.Seal(token);
        SqlSortSpillMetrics.RecordOutput(_metrics!, source.Statement);
        SqlRowCollector.ObserveSpill?.Invoke("output-spool");
        SqlSpilledResultSet result;
        try
        { result = new SqlSpilledResultSet(((DatabaseResultSet)MaterializeProjected(projections, [])).Columns,
            source.Statement, source.TransferOutput(), offset?.Count ?? 0, limit?.Count ?? -1, source.Owner, _definitions.StatementMemoryBudget - _metrics!.HashMemoryBytes, source.MaximumDecodedRowBytes,
            _metrics.LargeValueSources, ownsStatement: !source.SharedStatement, stageResult: _metrics!.IsStageResult, internalResult: _metrics.IsInternalResult); }
        catch (System.Exception exception) { if (!source.SharedStatement) { SqlSpilledResultSet.ReleaseAfterFailure(source.Statement, exception); } throw; }
        try
        {
            if (distinct) { result.Deduplicate(new GroupKeyComparer(projections.MapToArray(p => p.Collation.Resolve(evaluator.SubqueryValues))), _metrics!, _definitions.StatementMemoryBudget, token); }
            result.CaptureMetrics(_metrics!);
            return (DatabaseResult)result;
        }
        catch (System.Exception exception) { result.DisposeAfterFailure(exception); throw; }
    }
}
