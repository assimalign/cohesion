using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Executes bound plans against shared storage: table scans with predicate
/// filtering, projection/sort/limit for SELECT, typed writes for DML with
/// secondary-index maintenance, and catalog calls for DDL. Results are
/// sorted with a stable ORDER BY; without ORDER BY their order is unspecified
/// and may change with the chosen access path.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlPlanExecutor")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.DebugView))]
internal sealed partial class SqlPlanExecutor
{
    private static readonly string _errorExecutorEnsureLatestVersionFailure = ErrorMessages.ExecutorEnsureLatestVersionFailure;

    // Only partial-index statements create state. The executor is rooted throughout every
    // asynchronous preparation/apply attempt; its weak key adds no field or allocation to
    // ordinary DML, and no per-row dependent GC handle. Row arrays use reference identity.
    private static readonly ConditionalWeakTable<SqlPlanExecutor, Dictionary<(SqlCatalogTable, SqlCatalogIndex),
        (SqlBoundExpression Predicate, SqlExpressionEvaluator Evaluator, Dictionary<object?[], bool> Rows)>> _preparedIndexRows = new();
    private static readonly ConditionalWeakTable<BTreeIndex, BTreeIndex> _nullKeyDeleteIndexes = new();

    // Test seam: after the last row of each INSERT batch, inside its apply bracket.
    internal static Action? AfterInsertApplied { get; set; }
    internal static Action? AfterSelfCommit { get; set; }

    private readonly SqlStorage _storage;
    private readonly SqlCatalog _catalog;
    private readonly SqlIndexManager _indexManager;
    private readonly SqlBoundTableCache _definitions;

    /// <summary>
    /// The values this statement's subquery plans materialized, by slot: each slot is filled
    /// while the input plan its subquery belongs to runs. Null until the statement runs its first
    /// subquery plan.
    /// </summary>
    private SqlSubqueryValues? _subqueryValues;
    // Preserve the fitting executor's byte slot. Eligibility is fixed for all
    // bound expressions of this statement, even if another session refreshes DDL.
    private const byte functionStatement = 32;
    private byte _expressionFlags;
    private bool ContainsLike { get => (_expressionFlags & 1) != 0; set { if (value) { _expressionFlags |= 1; } } }
    private SqlValueSpillMode ValueSpillMode => (SqlValueSpillMode)((_expressionFlags >> 1) & 3);
    private bool CanSpillValues => ValueSpillMode is SqlValueSpillMode.ValueRuns or SqlValueSpillMode.ValueRunsAndIndexedPartitions;

    private SqlPlanExecutor CreateQueryChild()
        => new(_storage, _catalog, _indexManager, _definitions) { _expressionFlags = (byte)(_expressionFlags & 6), ForceHeapForCoveredReads = ForceHeapForCoveredReads };
    private bool _isDml;
    private SqlStatementMetrics? _metrics;

    /// <summary>Initializes an executor for one statement.</summary>
    /// <param name="storage">The database's data storage.</param>
    /// <param name="catalog">The database's catalog.</param>
    /// <param name="indexManager">The database's index manager.</param>
    /// <param name="definitions">
    /// The database's bound table versions: the bound CHECK predicates and DEFAULT values every
    /// write and every read of a missing trailing field use.
    /// </param>
    /// <remarks>
    /// The executor takes no parameter values: the planner bound each parameter's supplied value
    /// into the plan's expressions (<see cref="SqlBoundParameter"/>), so nothing looks one up by
    /// name while the statement runs.
    /// </remarks>
    /// <param name="usesSqlFunctions">Whether the statement needs a SQL function execution context.</param>
    internal SqlPlanExecutor(SqlStorage storage, SqlCatalog catalog, SqlIndexManager indexManager, SqlBoundTableCache definitions,
        bool usesSqlFunctions = false)
    {
        _storage = storage;
        _catalog = catalog;
        _indexManager = indexManager;
        _definitions = definitions;
        if (usesSqlFunctions) { _expressionFlags = functionStatement; }
    }

    /// <summary>
    /// The evaluator a plan's bound expressions run with: the statement's subquery values, and its
    /// cancellation token when a plan contains LIKE or the engine runs application code.
    /// Other plans still share the evaluator without subquery values or retained join columns,
    /// preserving their allocation budget even when their statement token is cancellable.
    /// </summary>
    private SqlExpressionEvaluator ExecutionEvaluator(SqlSubqueryValues? subqueryValues, CancellationToken cancellationToken,
        bool[]? sharedColumns = null, bool containsLike = false, DateTimeOffset? transactionTimestamp = null)
        => SqlExpressionEvaluator.ForExecution(subqueryValues,
            ContainsLike || containsLike || _definitions.Functions.RunsApplicationCode ? cancellationToken : default, sharedColumns, transactionTimestamp ?? ViewTransactionStart);

    internal Task<DatabaseResult> ExecuteAsync(SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        // Internal callers can execute a prepared plan without a session root.
        InstallStatementUsage(plan);
        if (plan is SqlRowScanPlan scan)
        {
            return !SqlJsonPathExecution.IsStatement(statement.Metrics) && PlanUsesJson(scan, cancellationToken)
                ? ExecuteJsonStatementAsync(scan, statement, cancellationToken)
                : ExecuteRowScanAsync(scan, _subqueryValues, statement, cancellationToken);
        }
        if (!SqlJsonPathExecution.IsStatement(statement.Metrics) && PlanUsesJson(plan, cancellationToken))
        { return ExecuteJsonStatementAsync(plan, statement, cancellationToken); }
        if (statement.Session is { } owner)
        {
            if (CanExecuteSpillSelect(plan, owner))
            { return ExecuteSpillRootAsync(plan, statement, cancellationToken, owner, null); }
            statement = statement.WithoutSession();
        }
        if (plan.ContainsRecursion && RecursiveState is null)
        { return ExecuteRecursiveStatementAsync(plan, statement, cancellationToken); }
        // Set before WITH and subquery materialization, and retain it in every child read.
        _isDml |= StatementInput(plan) is SqlInsertPlan or SqlInsertSelectPlan or SqlUpdatePlan or SqlDeletePlan or SqlMergePlan;
        return JoinedDml(plan) && statement.Metrics.JoinedDmlStatement is null
            ? ExecuteJoinedStatementAsync(plan, statement, cancellationToken)
            : statement.Metrics.IsAnalyzing ? ExecuteAnalyzedAsync(plan, statement, cancellationToken)
            : ExecuteCoreAsync(plan, statement, cancellationToken);
    }

    private async Task<DatabaseResult> ExecuteJsonStatementAsync(SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        using var work = SqlJsonPathExecution.ForStatement(statement.Metrics, _definitions.StatementMemoryBudget, cancellationToken);
        work.Enter();
        return await ExecuteAsync(plan, statement, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DatabaseResult> ExecuteAnalyzedAsync(SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var metrics = statement.Metrics;
        var frame = metrics.BeginAnalysisFrame();
        try
        {
            var result = await ExecuteCoreAsync(plan, statement, cancellationToken).ConfigureAwait(false);
            if (plan is SqlSelectPlan)
            {
                metrics.Analysis(plan)!.Candidates += metrics.RecordsExamined - frame.StartRecords - frame.ChildRecords;
            }
            else if (plan is SqlJoinPlan { Steps.Count: > 0 })
            {
                metrics.Analysis(plan)!.Candidates += metrics.JoinCandidatePairs - frame.StartPairs - frame.ChildPairs;
            }
            return result;
        }
        finally { metrics.EndAnalysisFrame(frame); }
    }

    private async Task<DatabaseResult> ExecuteCoreAsync(SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        bool statementRoot = _metrics is null;
        try
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            ContainsLike |= plan.ContainsLike;
            _metrics = statement.Metrics;
            if (RecursiveState is not null && StatementInput(plan) is SqlRelationPlan and not SqlLockRowsPlan)
            { return await ExecuteRecursiveQueryAsync(plan, statement, cancellationToken).ConfigureAwait(false); }
            // Keep the static plan as the eligibility key; LIMIT/OFFSET initialization may
            // create a fresh execution copy on every correlated invocation.
            var initialized = InitializeWindow(plan, cancellationToken);
            if (EmptyWindow(initialized, cancellationToken) is { } empty) { return empty; }
            if (TrialOf(initialized) is { } trial)
            { return await ExecuteReadTrialAsync(initialized, trial, statement, cancellationToken, statement.MembershipSession).ConfigureAwait(false); }
            switch (initialized)
            {
                case SqlLockRowsPlan locking:
                    return await ExecuteLockRowsAsync(locking, statement, cancellationToken).ConfigureAwait(false);
                case SqlWindowAggregatePlan window:
                    return await ExecuteWindowAggregateAsync(window, statement, cancellationToken).ConfigureAwait(false);
                case SqlDistinctOnPlan distinctOn:
                    return await ExecuteDistinctOnAsync(distinctOn, statement, cancellationToken, statement.MembershipSession).ConfigureAwait(false);
                case SqlSetOperationPlan set:
                    return await ExecuteSetOperationAsync(set, statement, cancellationToken).ConfigureAwait(false);
                case SqlConstantPlan constant:
                    if (_subqueryValues is { HasCorrelatedQueries: true })
                    {
                        return await ExecuteCorrelatedSelectAsync([Array.Empty<object?>()], constant.Projections,
                            constant.Where, constant.OrderBy, constant.Limit, constant.Offset, constant.IsDistinct,
                            statement, cancellationToken).ConfigureAwait(false);
                    }
                    var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
                    return MaterializeSelect(evaluator.Matches(constant.Where, []) ? [Array.Empty<object?>()] : [],
                        constant.Projections, constant.OrderBy, constant.Limit, constant.Offset, constant.IsDistinct,
                        evaluator, constant.OrderByProjections, cancellationToken,
                        incrementalDistinct: CanPipelinePlainDistinct(plan), spillOwner: statement.MembershipSession);
                case SqlWithPlan with:
                    foreach (var relation in RecursiveState is null ? with.Relations : Array.Empty<SqlDerivedRelation>())
                    {
                        await (statement.Metrics.JoinedDmlStatement is null
                            ? MaterializeRelationAsync(relation, statement, cancellationToken)
                            : MaterializeDmlSourceAsync(relation, statement, cancellationToken)).ConfigureAwait(false);
                    }
                    return await ExecuteAsync(with.Input, statement, cancellationToken).ConfigureAwait(false);
                case SqlDefinitionPlan definition:
                    return await ExecuteDefinitionAsync(definition, statement, cancellationToken).ConfigureAwait(false);
                case SqlSubqueryPlan subquery:
                    return await ExecuteSubqueriesAsync(subquery.Input, subquery.Queries, subquery.Deferred, statement, cancellationToken).ConfigureAwait(false);
                case SqlCorrelatedSubqueryPlan correlated:
                    return await ExecuteSubqueriesAsync(correlated.Input, correlated.Queries, correlated.Deferred, statement, cancellationToken).ConfigureAwait(false);
                case SqlInsertSelectPlan insertSelect:
                    _definitions.EnsurePredicatesResolved(insertSelect.Table, cancellationToken);
                    return await ExecuteInsertSelectAsync(insertSelect, statement, cancellationToken).ConfigureAwait(false);
                case SqlGroupPlan group:
                    return await ExecuteGroupAsync(group, statement, cancellationToken, (SqlGroupPlan)plan).ConfigureAwait(false);
                case SqlSystemViewPlan systemView:
                    return _subqueryValues is { HasCorrelatedQueries: true }
                        ? await ExecuteCorrelatedSelectAsync(ReadCorrelatedSystemRelation(systemView.View, statement, cancellationToken),
                            systemView.Projections, systemView.Where, systemView.OrderBy, systemView.Limit, systemView.Offset,
                            systemView.IsDistinct, statement, cancellationToken).ConfigureAwait(false)
                        : ExecuteSystemView(systemView, statement, cancellationToken, plan, statement.MembershipSession);
                case SqlSelectPlan select:
                    return _subqueryValues is { HasCorrelatedQueries: true } || select.IsDistinct && Strategy(select.Access)?.Slots is not null
                        ? await OrderedCorrelatedScanAsync(select, statement, cancellationToken, statement.MembershipSession).ConfigureAwait(false)
                        : ExecuteSelect(select, statement, cancellationToken, retainRows: null, retentionPlan: plan, spillOwner: statement.MembershipSession);
                case SqlJoinPlan join:
                    // Keep this dispatcher Task-based: a new ValueTask awaiter would grow
                    // its state machine even for ordinary DML with exact allocation guards.
                    return await (DriverStrategy(join) is not null
                        ? ExecuteOrderedJoinAsync(join, null, statement, cancellationToken, null)
                        : CanPipelineJoinOutput((SqlJoinPlan)plan)
                        ? ExecutePipelinedJoinAsync(join, statement, cancellationToken).AsTask()
                        : ExecuteJoinAsync(join, statement, cancellationToken)).ConfigureAwait(false);
                case SqlInsertPlan insert:
                    _definitions.EnsurePredicatesResolved(insert.Table, cancellationToken);
                    return await ExecuteInsertAsync(insert, statement, cancellationToken).ConfigureAwait(false);
                case SqlUpdatePlan update:
                    _definitions.EnsurePredicatesResolved(update.Table, cancellationToken);
                    return await ExecuteUpdateAsync(update, statement, cancellationToken).ConfigureAwait(false);
                case SqlDeletePlan delete:
                    _definitions.EnsurePredicatesResolved(delete.Table, cancellationToken, checkConstraints: false);
                    return await ExecuteDeleteAsync(delete, statement, cancellationToken).ConfigureAwait(false);
                case SqlMergePlan merge:
                    _definitions.EnsurePredicatesResolved(merge.Table, cancellationToken);
                    return await ExecuteMergeAsync(merge, statement, cancellationToken).ConfigureAwait(false);
                case SqlSequencePlan sequence:
                    return await ExecuteSequenceDdlAsync(sequence, statement, cancellationToken).ConfigureAwait(false);
                case SqlCreateTablePlan create:
                    return await ExecuteCreateTableAsync(create, statement, cancellationToken).ConfigureAwait(false);
                case SqlCreateTableAsPlan create:
                    return await ExecuteCreateTableAsAsync(create, statement, cancellationToken).ConfigureAwait(false);
                case SqlCreateViewPlan createView:
                    return await ExecuteCreateViewAsync(createView, statement, cancellationToken).ConfigureAwait(false);
                case SqlDropViewPlan dropView:
                    return await ExecuteDropViewAsync(dropView, statement, cancellationToken).ConfigureAwait(false);
                case SqlCreateSchemaPlan createSchema:
                    return await ExecuteCreateSchemaAsync(createSchema, statement, cancellationToken).ConfigureAwait(false);
                case SqlTruncatePlan truncate:
                    return await ExecuteTruncateAsync(truncate, statement, cancellationToken).ConfigureAwait(false);
                case SqlDropTablePlan drop:
                    return await ExecuteDropTableAsync(drop, statement, cancellationToken).ConfigureAwait(false);
                case SqlDropSchemaPlan dropSchema:
                    return await ExecuteDropSchemaAsync(dropSchema, statement, cancellationToken).ConfigureAwait(false);
                case SqlCreateIndexPlan createIndex:
                    return await ExecuteCreateIndexAsync(createIndex, statement, cancellationToken).ConfigureAwait(false);
                case SqlDropIndexPlan dropIndex:
                    return await ExecuteDropIndexAsync(dropIndex, statement, cancellationToken).ConfigureAwait(false);
                case SqlAlterIdentityPlan identity:
                    return await ExecuteAlterIdentityAsync(identity, statement, cancellationToken).ConfigureAwait(false);
                case SqlAddColumnPlan addColumn:
                    return await ExecuteAddColumnAsync(addColumn, statement, cancellationToken).ConfigureAwait(false);
                case SqlRenamePlan rename:
                    return await ExecuteRenameAsync(rename, statement, cancellationToken).ConfigureAwait(false);
                case SqlAlterColumnPlan alterColumn:
                    return await ExecuteAlterColumnAsync(alterColumn, statement, cancellationToken).ConfigureAwait(false);
                case SqlAddConstraintPlan addConstraint:
                    return await ExecuteAddConstraintAsync(addConstraint, statement, cancellationToken).ConfigureAwait(false);
                case SqlDropConstraintPlan dropConstraint:
                    return await ExecuteDropConstraintAsync(dropConstraint, statement, cancellationToken).ConfigureAwait(false);
                case SqlDropColumnPlan dropColumn:
                    return await ExecuteDropColumnAsync(dropColumn, statement, cancellationToken).ConfigureAwait(false);
                default:
                    throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.PlanNotExecutable, plan.GetType().Name));
            }
        }
        finally
        {
            if (statementRoot && _isDml && statement.Metrics.References is { } references)
            { references.ForgetCheckedRows(); }
            if (statementRoot && _materializedRelations is { } relations) { ReleaseRelations(relations); }
            if (statementRoot && _subqueryValues is null) { statement.Metrics.Spill?.Kept?.Dispose(); }
        }
    }

    // ── SELECT ─────────────────────────────────────────────────────────

    private DatabaseResult ExecuteSelect(SqlSelectPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
        => ExecuteSelect(plan, statement, cancellationToken, retainRows: null);

    private DatabaseResult ExecuteSelect(SqlSelectPlan plan, SqlStatementContext statement, CancellationToken cancellationToken,
        int? retainRows, SqlPlan? retentionPlan = null, SqlDatabaseSession? spillOwner = null, SqlGroupPlan? hashInput = null)
    {
        if ((plan.Access is SqlCoveredIndexPath covered ? covered.Seek : plan.Access) is SqlOrderedIndexPath ordered) { return ExecuteOrderedSelect(plan, ordered, statement, cancellationToken, retentionPlan, spillOwner, hashInput); }
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        if (plan.Access is SqlFullTextPath { TopK: true } text && plan.Limit is { Expression: null, Count: <= int.MaxValue } limit &&
            TryTopPostings(plan.Source, text, (int)limit.Count, evaluator, statement, cancellationToken) is { } best)
        {
            statement.Metrics.AccessPath = "fulltext-top:" + text.Index.Name;
            return MaterializeSelect(best, plan.Projections, [], limit, null, false, evaluator,
                plan.OrderByProjections, cancellationToken, retainRows: retainRows, spillOwner: spillOwner, hashInput: hashInput);
        }
        if (plan is SqlNearestSelectPlan { Path: { } path } nearest && TryNearest(nearest, path, evaluator, statement, cancellationToken) is { } closest)
        {
            statement.Metrics.AccessPath = "spatial-nearest:" + path.Index.Name;
            return MaterializeSelect(closest, plan.Projections, [], plan.Limit, plan.Offset, false, evaluator,
                plan.OrderByProjections, cancellationToken, retainRows: retainRows, spillOwner: spillOwner, hashInput: hashInput);
        }
        // An incomplete stored predicate leaves the original WHERE as the residual.
        return MaterializeSelect(StoredFilter(plan) is { } filter
            ? FilteredRows(plan, filter, evaluator, statement, cancellationToken) : Matches(),
            plan.Projections, plan.OrderBy, plan.Limit, plan.Offset,
            plan.IsDistinct, evaluator, plan.OrderByProjections, cancellationToken,
            incrementalDistinct: CanPipelinePlainDistinct(retentionPlan ?? plan), retainRows: retainRows,
            spillOwner: spillOwner, hashInput: hashInput, pricedPage: plan.Limit is not null && plan.OrderBy.Count != 0 &&
                (plan.Access is SqlScanPath { Cost: not null } or SqlIndexSeekPath { Cost: not null } ||
                 // Binding can exclude an observable projection before the cost comparison.
                 plan.Where is not null && _catalog.GetPlanningIndexes(plan.Table.ObjectId).Count != 0));

        IEnumerable<object?[]> Matches()
        {
            foreach (var (_, values) in EnumerateRows(plan.Source, plan.Access, statement, cancellationToken))
            {
                if (evaluator.Matches(plan.Where, values)) { yield return values; }
            }
        }
    }

    // Resolve once before omitting the sort. A detached/replaced tree falls back to
    // a heap scan with the original ordering. The statement's reclamation horizon
    // retains a successfully resolved handle's pages even if DROP detaches it later.
    private bool TryResolveOrderedTree(SqlSelectPlan plan, SqlOrderedIndexPath path, SqlStatementContext statement,
        out BTreeIndex tree)
    {
        if (plan.Access is SqlCoveredIndexPath covered) { tree = covered.Tree; }
        else if (!TryResolveSeekTree(plan.Table, path.Index, out tree)) { return false; }
        statement.Metrics.AccessPath = "ordered:" + path.Index.Name + (path.Reverse ? ":backward" : ":forward");
        return true;
    }

    private DatabaseResult ExecuteOrderedSelect(SqlSelectPlan plan, SqlOrderedIndexPath path,
        SqlStatementContext statement, CancellationToken cancellationToken, SqlPlan? retentionPlan = null, SqlDatabaseSession? spillOwner = null, SqlGroupPlan? hashInput = null)
    {
        if (!TryResolveOrderedTree(plan, path, statement, out var tree))
        {
            return ExecuteSelect(plan with { Access = SqlScanPath.Instance }, statement, cancellationToken, retainRows: null,
                retentionPlan: retentionPlan ?? plan, spillOwner: spillOwner, hashInput: hashInput);
        }
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        return MaterializeSelect(Matches(), plan.Projections, [], plan.Limit, plan.Offset,
            plan.IsDistinct, evaluator, plan.OrderByProjections, cancellationToken,
            incrementalDistinct: CanPipelineOrderedDistinct(retentionPlan ?? plan), orderedInput: true, spillOwner: spillOwner, hashInput: hashInput);

        IEnumerable<object?[]> Matches()
        {
            foreach (var (_, values) in plan.Access is SqlCoveredIndexPath leaf
                ? ReadCoveredAccess(plan.Source, leaf, statement, cancellationToken)
                : SeekRows(plan.Source, path, tree, statement, cancellationToken))
            {
                var progress = path.Strategy as RunningRead;
                if (progress is not null) { progress.Read++; }
                if (evaluator.Matches(plan.Where, values))
                {
                    if (progress is not null) { progress.Found++; }
                    yield return values;
                }
                progress?.Check();
            }
        }
    }

    /// <summary>Applies the common SELECT projection, ordering, distinctness and window.</summary>
    private DatabaseResult MaterializeSelect(IEnumerable<object?[]> matches, IReadOnlyList<SqlProjection> projections,
        IReadOnlyList<SqlBoundOrdering> orderBy, SqlRowCount? limit, SqlRowCount? offset,
        bool isDistinct, SqlExpressionEvaluator evaluator,
        IReadOnlyDictionary<SqlExpression, int>? orderByProjections, CancellationToken cancellationToken,
        bool incrementalDistinct = false, int? retainRows = null, SqlDatabaseSession? spillOwner = null, SqlGroupPlan? hashInput = null,
        bool orderedInput = false, bool pricedPage = false)
    {
        if (isDistinct && incrementalDistinct)
        { return ProjectUnorderedDistinct(matches, projections, limit, offset, evaluator, cancellationToken, spillOwner, orderedInput); }
        var memory = SqlWindowMemory.TakeOutput(_metrics, projections) ?? RecursiveScratch;
        var projected = ProjectAndSortRows(memory, matches, projections, orderBy, evaluator, orderByProjections, cancellationToken,
            out var spilled, isDistinct ? null : limit, isDistinct ? null : offset, retainRows, spillOwner, isDistinct, limit, offset, hashInput, pricedPage);
        if (spilled is not null) { return spilled; }

        return FinishSelect(projected, projections, limit, offset, isDistinct, evaluator, cancellationToken, memory: memory,
            spillOwner: retainRows is null ? spillOwner : null);
    }

    private DatabaseResult FinishSelect(List<object?[]> projected, IReadOnlyList<SqlProjection> projections,
        SqlRowCount? limit, SqlRowCount? offset, bool isDistinct, SqlExpressionEvaluator evaluator, CancellationToken cancellationToken,
        Collation[]? projectionCollations = null, SqlWindowMemory? memory = null, SqlDatabaseSession? spillOwner = null)
    {
        long retainedBytes = 0;
        try
        {
            if (isDistinct)
            {
                try
                {
                    if (memory is null) { retainedBytes = AdmitSelectRows(projected, cancellationToken); }
                    projected = Deduplicate(projected, projections, evaluator, cancellationToken, projectionCollations, memory);
                }
                catch (SqlExecutionException failure) when (memory is null && spillOwner?.Database.Engine.TempSpace is not null &&
                    failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
                {
                    SqlOperatorSpillRefusal.RecordOutputHandoff(_metrics!, failure);
                    return DeduplicateInFile(projected, projections, limit, offset, evaluator, projectionCollations,
                        ref retainedBytes, spillOwner, cancellationToken);
                }
            }

            return MaterializeProjected(projections, isDistinct ? ApplyRowWindow(projected, limit, offset) : projected);
        }
        finally { ReleaseSelectMemory(ref retainedBytes); }
    }

    private static DatabaseResult MaterializeProjected(IReadOnlyList<SqlProjection> projections,
        List<object?[]> rows, long affectedCount = -1)
    {
        var columns = new DatabaseColumn[projections.Count];
        for (int i = 0; i < projections.Count; i++)
        {
            columns[i] = new DatabaseColumn
            {
                Name = projections[i].Name,
                Ordinal = i,
                Type = projections[i].Type,
                ElementType = projections[i].ElementType,
                MaxLength = projections[i].MaxLength,
                IsNullable = projections[i].IsNullable,
            };
        }

        return new SqlMaterializedResultSet(columns, rows, affectedCount);
    }

    /// <summary>Bounds nonnegative Int64 counts by the materialized rows before narrowing.</summary>
    private static List<object?[]> ApplyRowWindow(List<object?[]> rows, SqlRowCount? limit, SqlRowCount? offset)
    {
        // Planning rejects negative counts. The collection bounds make both checked casts safe,
        // even at Int64.MaxValue, without adding the requested offset and limit.
        int start = checked((int)Math.Min(offset?.Count ?? 0, rows.Count));
        int count = checked((int)Math.Min(limit?.Count ?? rows.Count, rows.Count - start));
        if (start + count < rows.Count) { rows.RemoveRange(start + count, rows.Count - start - count); }
        if (start > 0) { rows.RemoveRange(0, start); }
        return rows;
    }

    /// <summary>
    /// Keeps source columns available for scalar keys and materializes output values
    /// once for aliases and ordinals, matching grouped-query ordering semantics.
    /// </summary>
    private List<object?[]> ProjectAndSortRows(SqlWindowMemory? memory, IEnumerable<object?[]> matches,
        IReadOnlyList<SqlProjection> projections, IReadOnlyList<SqlBoundOrdering> orderBy,
        SqlExpressionEvaluator evaluator, IReadOnlyDictionary<SqlExpression, int>? outputSlots, CancellationToken cancellationToken,
        out DatabaseResult? spilled, SqlRowCount? limit = null, SqlRowCount? offset = null, int? retainRows = null,
        SqlDatabaseSession? spillOwner = null, bool isDistinct = false, SqlRowCount? resultLimit = null, SqlRowCount? resultOffset = null, SqlGroupPlan? hashInput = null,
        bool pricedPage = false)
    {
        spilled = null;
        SqlSelectMemory outputBytes = default, sourceBytes = default, sortedBytes = default;
        List<object?[]>? unorderedRows = null;
        SqlWindowInputSpool? windowSpool = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (orderBy.Count == 0)
            {
                // The common scan needs only its output list. Avoid allocating sort state
                // for an unordered query, including the unlimited single-row lookup path.
                // A derived relation can take the completed list when retaining its
                // cells requires neither a type conversion nor a binary copy.
                List<object?[]> projected = memory is SqlWindowMemory.Positional { Active: true, ProjectingResult: true } &&
                    _metrics!.IsInternalResult && !isDistinct &&
                    projections.TrueForAll(p => SqlFunctionResolver.IsNumeric(p.Type) || p.Type == DatabaseType.Boolean)
                    ? new WindowOutputRows() : new List<object?[]>();
                SqlOutputSpool? outputSpool = null;
                unorderedRows = projected;
                long skip = offset?.Count ?? 0;
                long remaining = limit?.Count ?? long.MaxValue;
                if (retainRows is { } bound) { remaining = Math.Min(remaining, bound); }
                // A window's stored scan has a dedicated identity projection. Its decoder
                // already detached the row, including the markers for out-of-line values.
                bool passScanRows = memory is SqlWindowMemory.Positional { PassScanRows: true, ProjectingResult: false };
                using var inputs = matches.GetEnumerator();
                while (inputs.MoveNext())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var output = passScanRows ? inputs.Current : ProjectRow(inputs.Current, projections, evaluator, cancellationToken);
                    if (skip > 0) { skip--; continue; }
                    if (memory is not { ProjectingResult: true } && SqlWindowInputSpool.Retain(projected, output, memory, _metrics,
                        _definitions.StatementMemoryBudget, spillOwner, cancellationToken, ref windowSpool))
                    { if (--remaining == 0) { break; } continue; }
                    if (outputSpool is not null)
                    { outputSpool.Append(output, cancellationToken); }
                    else
                    {
                        try
                        {
                            if (memory is null) { RetainSelectRow(ref outputBytes, output); }
                            else if (memory.ProjectingResult) { memory.Retain(output); }
                            projected.Add(output);
                        }
                        catch (SqlExecutionException failure) when (memory is SqlWindowMemory.Stage { ProjectingResult: true, RunsOnce: true } window &&
                            spillOwner is not null && SqlWindowInputSpool.IsMemoryRefusal(failure))
                        {
                            // The window cannot start again. Drain the already evaluated
                            // prefix once, then continue with the next input row.
                            window.RecordSpillRefusal(failure);
                            outputSpool = SqlOutputSpool.Add(projected, output, ref outputBytes, _metrics!,
                                _definitions.StatementMemoryBudget, spillOwner, cancellationToken, memory);
                        }
                        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode
                            && hashInput is not null && CanSpillHashGroup(hashInput, spillOwner))
                        {
                            SqlOperatorSpillRefusal.RecordOutputHandoff(_metrics!, failure);
                            spilled = SpoolHashGroupInput(projected, output, inputs, projections, evaluator, ref outputBytes, spillOwner!, cancellationToken);
                            return [];
                        }
                        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode
                            && memory is null && hashInput is null && spillOwner?.Database.Engine.TempSpace is not null && retainRows is null)
                        {
                            SqlOperatorSpillRefusal.RecordOutputHandoff(_metrics!, failure);
                            outputSpool = SqlOutputSpool.Add(projected, output, ref outputBytes, _metrics!, _definitions.StatementMemoryBudget, spillOwner, cancellationToken);
                        }
                    }
                    if (--remaining == 0) { break; }
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (retainRows is not null) { _definitions.ObserveSelectRetention?.Invoke("subquery-body", true, projected.Count); }
                if (windowSpool is not null)
                { spilled = windowSpool.Take(((DatabaseResultSet)MaterializeProjected(projections, [])).Columns); windowSpool = null; return []; }
                if (outputSpool is { } completed)
                {
                    var result = completed.Take(((DatabaseResultSet)MaterializeProjected(projections, [])).Columns, cancellationToken,
                        isDistinct ? resultOffset?.Count ?? 0 : 0, isDistinct ? resultLimit?.Count ?? -1 : -1);
                    if (isDistinct)
                    {
                        var collations = new Collation[projections.Count];
                        for (int i = 0; i < collations.Length; i++)
                        { collations[i] = projections[i].Collation.Resolve(evaluator.SubqueryValues); }
                        result.Deduplicate(new GroupKeyComparer(collations),
                            _metrics!, _definitions.StatementMemoryBudget, cancellationToken, ordered: false);
                        result.CaptureMetrics(_metrics!);
                    }
                    spilled = result; return [];
                }
                return projected;
            }
            if (orderBy is not SqlDistinctOnOrdering && DeferProjection(projections, pricedPage ? limit : null) &&
                !OrderingUsesSequence(projections, outputSlots?.Values))
            {
                // PostgreSQL planner.c:6703-6763 postpones volatile outputs independent of
                // sorting. Alias/ordinal keys need only their referenced, non-sequence outputs.
                using var sources = new SqlRowCollector(orderBy, evaluator.SubqueryValues, limit, offset, cancellationToken, _metrics, SelectBufferBudget, output: memory, catalog: _catalog, projected: false);
                var completed = OutputSlots(outputSlots);
                foreach (var source in matches)
                {
                    var orderedRow = OrderingRow(source, projections, completed, evaluator, cancellationToken);
                    var keys = sources.Keys();
                    for (int index = 0; index < keys.Length; index++) { keys[index] = evaluator.Evaluate(orderBy[index].Key, orderedRow); }
                    sources.Add(orderedRow, keys);
                }
                var selected = sources.Finish(resolveEmptyCollations: false, includeOffset: true);
                if (memory is null) { sourceBytes.Bytes = AdmitSelectRows(selected, cancellationToken); }
                var projected = new List<object?[]>(selected.Count);
                foreach (var source in selected)
                {
                    var output = ProjectRow(source, projections, evaluator, cancellationToken, completed,
                        completed is { Count: > 0 } ? source.Length - projections.Count : 0);
                    if (memory is null) { RetainSelectRow(ref outputBytes, output); }
                    else { memory.Retain(output); }
                    projected.Add(output);
                }
                return ApplyRowWindow(projected, limit, offset);
            }
            if (orderBy is not SqlDistinctOnOrdering && outputSlots is not { Count: > 0 } && projections.Exists(projection => ContainsVolatileCall(projection.Value)))
            {
                // Preserve the old sort-then-project path, including its call count before
                // pagination. PostgreSQL planner.c:6649-6662 likewise postpones independent
                // volatile outputs. Aliases/ordinals still require projection before sorting.
                var sources = new List<object?[]>();
                try
                {
                    foreach (var source in matches)
                    { if (RetainStagedSortSource(sources, source, ref sourceBytes, orderBy, spillOwner, cancellationToken)) { sources.Add(source); } }
                    if (sourceBytes.Spool is SqlStagedSortSource spooled)
                    { spilled = MaterializeStagedSort(spooled, projections, orderBy, resultLimit, resultOffset, isDistinct, evaluator, outputSlots, cancellationToken, deferProjection: true); return []; }
                    if (_metrics is not null) { _metrics.PeakOrderedRows = Math.Max(_metrics.PeakOrderedRows, sources.Count); }
                    if (sources.Count == 0) { return []; }
                    List<object?[]> sorted;
                    try
                    {
                        bool handoffAllowed = spillOwner is not null && orderBy.TrueForAll(order => order.Collation.IsFixed);
                        sorted = !_catalog.ForceValueSortForTest && RecursiveState is null && SqlByteOrder.CanEncode(orderBy)
                            ? SortEncodedRows(sources, orderBy, evaluator, cancellationToken, handoffAllowed, sourceBytes.Bytes, spillOwner)
                            : SortRows(sources, orderBy, evaluator, cancellationToken, handoffAllowed);
                    }
                    catch (SqlSortBudgetHandoff handoff)
                    {
                        spilled = MaterializeSortHandoff(handoff, sources, ref sourceBytes, projections, orderBy,
                            resultLimit, resultOffset, isDistinct, evaluator, cancellationToken, spillOwner!);
                        return [];
                    }
                    bool inPlace = ReferenceEquals(sorted, sources);
                    if (!inPlace)
                    {
                        foreach (var source in sorted) { RetainSelectRow(ref sortedBytes, source); }
                    }
                    var projected = new List<object?[]>(sorted.Count);
                    try
                    {
                        for (int i = 0; i < sorted.Count; i++)
                        {
                            var output = ProjectRow(sorted[i], projections, evaluator, cancellationToken);
                            memory?.Retain(output);
                            // The rows of a sort in place can fill the limit. Each one leaves when
                            // it is projected, so a file of the output can count on the others.
                            if (inPlace) { DrainRow(sources, i, ref sourceBytes); }
                            if (memory is not null || RetainStagedSortSource(projected, output, ref outputBytes,
                                orderBy, spillOwner, cancellationToken, sequential: inPlace, waiting: inPlace ? sourceBytes.Bytes : 0)) { projected.Add(output); }
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        if (outputBytes.Spool is SqlStagedSortSource outputSpool)
                        {
                            sources.Clear(); sources.Capacity = 0; sorted.Clear(); sorted.Capacity = 0;
                            ReleaseSelectMemory(ref sourceBytes); ReleaseSelectMemory(ref sortedBytes);
                            spilled = FinishStagedOutput(outputSpool, projections, resultLimit, resultOffset, isDistinct, evaluator, cancellationToken);
                            return [];
                        }
                        return ApplyRowWindow(projected, limit, offset);
                    }
                    catch (Exception exception) { SqlStagedSortSource.Release(ref outputBytes, exception); throw; }
                    finally { SqlStagedSortSource.Release(ref outputBytes); }
                }
                catch (Exception exception) { SqlStagedSortSource.Release(ref sourceBytes, exception); throw; }
                finally { SqlStagedSortSource.Release(ref sourceBytes); }
            }
            using var rows = new SqlRowCollector(orderBy, evaluator.SubqueryValues, limit, offset, cancellationToken, _metrics, SelectBufferBudget, output: memory, catalog: _catalog);
            foreach (var source in matches)
            {
                var output = ProjectRow(source, projections, evaluator, cancellationToken);
                var orderedRow = source;
                if (outputSlots is { Count: > 0 } && !rows.ReadsOutput)
                {
                    // Output aliases/ordinals follow the source slots. This combined row is
                    // transient: only completed outputs and fixed keys survive this iteration.
                    orderedRow = new object?[source.Length + output.Length];
                    source.CopyTo(orderedRow, 0);
                    output.CopyTo(orderedRow, source.Length);
                }
                var keys = rows.Keys();
                for (int i = 0; i < keys.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    keys[i] = rows.ReadsOutput ? SqlLargeValue.Read(output[orderBy[i].OutputIndex])
                        : evaluator.Evaluate(orderBy[i].Key, orderedRow);
                }
                rows.Add(output, keys, spillOwner);
                if (rows.IsComplete) { break; }
            }
            // The base ordinary SELECT skips sort/collation resolution over empty input.
            if (rows.HasSpilled)
            { spilled = FinishCollected(rows, projections, resultLimit, resultOffset, isDistinct, evaluator, cancellationToken, resolveEmptyCollations: false); return []; }
            return rows.Finish(resolveEmptyCollations: false);
        }
        catch (Exception failure) { if (unorderedRows is not null) { SqlOutputSpool.Release(ref outputBytes, failure); } throw; }
        finally
        {
            try { if (unorderedRows is not null) { windowSpool?.Dispose(); SqlOutputSpool.Release(ref outputBytes); } }
            finally { ReleaseSelectMemory(ref sortedBytes); ReleaseSelectMemory(ref sourceBytes); ReleaseSelectMemory(ref outputBytes); }
        }
    }

    private static object?[] OrderingRow(object?[] source, IReadOnlyList<SqlProjection> projections,
        IReadOnlySet<int>? outputSlots, SqlExpressionEvaluator evaluator, CancellationToken cancellationToken)
    {
        if (outputSlots is not { Count: > 0 }) { return source; }
        var orderedRow = new object?[source.Length + projections.Count];
        source.CopyTo(orderedRow, 0);
        foreach (int index in outputSlots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var projection = projections[index];
            orderedRow[source.Length + index] = projection.ColumnOrdinal is int ordinal ? evaluator.DeliverColumn(source, ordinal)
                : NormalizeGroupValue(evaluator.Evaluate(projection.Value!, source, copySharedBinary: true), projection.Type);
        }
        return orderedRow;
    }

    internal static bool ApplicationKey(SqlBoundExpression? expression)
    {
        if (expression is null or SqlBoundColumn or SqlBoundSlot or SqlBoundConstant) { return false; }
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlBoundCall call && !SqlStandardLibrary.Contains(call.Function)) { return true; }
        if (expression is SqlBoundCase choice)
        {
            if (ApplicationKey(choice.ElseResult)) { return true; }
            foreach (var clause in choice.Whens) { if (ApplicationKey(clause.Result)) { return true; } }
        }
        if (expression is SqlBoundCoalesce coalesce && coalesce.Arguments.Exists(ApplicationKey)) { return true; }
        return AnyChild(expression, ApplicationKey);
    }

    private static bool ContainsVolatileCall(SqlBoundExpression? expression)
    {
        if (expression is SqlBoundSequence) { return true; }
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is null) { return false; }
        if (expression is SqlBoundCall { Function.Volatility: SqlFunctionVolatility.Volatile }) { return true; }
        if (expression is SqlBoundCase choice)
        {
            if (ContainsVolatileCall(choice.Input) || ContainsVolatileCall(choice.ElseResult)) { return true; }
            foreach (var when in choice.Whens)
            {
                if (ContainsVolatileCall(when.Condition) || ContainsVolatileCall(when.Result)) { return true; }
            }
        }
        if (expression is SqlBoundLogical logical && logical.Operands.Exists(ContainsVolatileCall)) { return true; }
        if (expression is SqlBoundCoalesce coalesce && coalesce.Arguments.Exists(ContainsVolatileCall)) { return true; }
        return AnyChild(expression, ContainsVolatileCall);
    }

    private static bool ContainsSequenceCall(SqlBoundExpression? expression)
    {
        if (expression is null) { return false; }
        if (expression is SqlBoundSequence) { return true; }
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlBoundCase choice)
        {
            if (ContainsSequenceCall(choice.Input) || ContainsSequenceCall(choice.ElseResult)) { return true; }
            foreach (var when in choice.Whens)
            { if (ContainsSequenceCall(when.Condition) || ContainsSequenceCall(when.Result)) { return true; } }
        }
        if (expression is SqlBoundLogical logical && logical.Operands.Exists(ContainsSequenceCall)) { return true; }
        if (expression is SqlBoundCoalesce coalesce && coalesce.Arguments.Exists(ContainsSequenceCall)) { return true; }
        return AnyChild(expression, ContainsSequenceCall);
    }

    // A volatile output independent of the sort keys has the same evaluation
    // boundary as a sequence. OrderingRow computes only referenced slots.
    private static bool DeferProjection(IReadOnlyList<SqlProjection> projections, SqlRowCount? limit)
        => HasSequenceProjection(projections) ||
            limit is not null && projections.Exists(p => RetentionHasVolatileCall(p.Value));

    private static bool HasSequenceProjection(IReadOnlyList<SqlProjection>? projections)
    {
        if (projections is null || SqlSequenceExecution.Current is null) { return false; }
        foreach (var projection in projections) { if (ContainsSequenceCall(projection.Value)) { return true; } }
        return false;
    }

    private static bool OrderingUsesSequence(IReadOnlyList<SqlProjection> projections, IEnumerable<int>? slots)
    {
        if (slots is not null)
        {
            foreach (int index in slots) { if (ContainsSequenceCall(projections[index].Value)) { return true; } }
        }
        return false;
    }

    private static object?[] ProjectRow(object?[] row, IReadOnlyList<SqlProjection> projections,
        SqlExpressionEvaluator evaluator, CancellationToken cancellationToken,
        IReadOnlySet<int>? completed = null, int projectionStart = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (projections is SqlFrameInterval interval && completed is null) { return interval.Copy(row, evaluator); }
        using var rowScope = SqlSequenceExecution.Current?.BeginRow();
        var output = new object?[projections.Count];
        long largeLength = 0;
        for (int i = 0; i < output.Length; i++)
        {
            var projection = projections[i];
            output[i] = completed?.Contains(i) == true ? row[projectionStart + i]
                : projection.ColumnOrdinal is int ordinal
                    ? row[ordinal] is SqlLargeValue large ? DeliverLargeValue(large, projection, ref largeLength) : evaluator.DeliverColumn(row, ordinal)
                : NormalizeGroupValue(evaluator.Evaluate(projection.Value!, row, copySharedBinary: true), projection.Type);
            if (output[i] is byte[])
            {
                // One decoded cell can be projected more than once, directly or through CASE,
                // COALESCE or an identity CAST. Transfer its first use; copy subsequent uses.
                for (int previous = 0; previous < i; previous++)
                {
                    if (ReferenceEquals(output[previous], output[i]))
                    {
                        output[i] = SqlBinaryValue.CopyShared(output[i]);
                        break;
                    }
                }
            }
        }
        return output;
    }

    internal static int CompareOrderingValues(object? left, object? right, int direction, int nullComparison, Collation collation)
    {
        // NULL placement is independent of direction; the default was resolved during binding.
        if (left is null) { return right is null ? 0 : nullComparison; }
        if (right is null) { return -nullComparison; }
        return direction * Math.Sign(SqlValueComparer.Compare(left, right, collation));
    }

    private List<object?[]> SortRows(List<object?[]> rows, IReadOnlyList<SqlBoundOrdering> orderBy,
        SqlExpressionEvaluator evaluator, CancellationToken cancellationToken, bool captureBudgetRefusal = false,
        SqlByteOrder? prefix = null)
    {
        SqlSelectMemory keyBytes = default, sortedBytes = default;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            int operations = 0;
            var collations = orderBy.MapToArray(ordering => ordering.Collation.Resolve(evaluator.SubqueryValues));
            // The bytes of a prefix hold copies of its values. A key without a volatile call or a
            // subquery gives the original again, so a wide value that rows share counts once.
            var plain = prefix is null ? [] : orderBy.MapToArray(ordering => !ContainsVolatileCall(ordering.Key) && !HasRetentionSubquery(ordering.Key));
            // The keys of a row are evaluated once, before the sort compares any of them.
            var keyed = new (object?[] Row, object?[] Keys)[rows.Count];
            for (int i = 0; i < keyed.Length; i++)
            {
                PollCancellation();
                object?[] keys;
                if (prefix is null)
                {
                    keys = new object?[orderBy.Count];
                    for (int key = 0; key < keys.Length; key++)
                    {
                        PollCancellation();
                        keys[key] = evaluator.Evaluate(orderBy[key].Key, rows[i]);
                    }
                }
                else if (i == prefix.Count)
                {
                    keys = prefix.Keys;
                    prefix.Clear();
                    prefix = null;
                }
                else
                {
                    keys = prefix.Values(i, null);
                    for (int key = 0; key < keys.Length; key++)
                    {
                        if (plain[key]) { keys[key] = evaluator.Evaluate(orderBy[key].Key, rows[i]); }
                    }
                }
                keyed[i] = (rows[i], keys);
                try
                {
                    RetainSelectRow(ref keyBytes, keys, overhead: 64);
                    // Admit the fixed sorted-output slot with its input, before the result retains it.
                    RetainSelectRow(ref sortedBytes, rows[i]);
                }
                catch (SqlExecutionException exception) when (captureBudgetRefusal &&
                    exception.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
                {
                    throw new SqlSortBudgetHandoff(keyed, i + 1, keyBytes.Bytes + sortedBytes.Bytes, exception);
                }
            }

            var order = SqlListExtensions.Ordinals(0, keyed.Length);
            try
            {
                Array.Sort(order, (left, right) =>
                {
                    for (int i = 0; i < collations.Length; i++)
                    {
                        PollCancellation();
                        int compared = CompareOrderingValues(keyed[left].Keys[i], keyed[right].Keys[i],
                            orderBy[i].IsDescending ? -1 : 1, orderBy[i].NullsFirst ? -1 : 1, collations[i]);
                        if (compared != 0) { return compared; }
                    }
                    // Rows with equal keys keep their input order.
                    return left.CompareTo(right);
                });
                var sorted = new List<object?[]>(order.Length);
                foreach (int index in order) { PollCancellation(); sorted.Add(keyed[index].Row); }
                cancellationToken.ThrowIfCancellationRequested();
                return sorted;
            }
            catch (InvalidOperationException exception) when (exception.InnerException is DatabaseException or OperationCanceledException)
            {
                // The runtime sort wraps a throwing comparer in InvalidOperationException.
                // Two keys the value order cannot compare are a statement error, so the
                // comparer's own DatabaseException is the failure, not a session-ending fault.
                ExceptionDispatchInfo.Throw(exception.InnerException);
                throw;
            }

            void PollCancellation()
            {
                // Bound cancellation latency during both key evaluation and the runtime's sort.
                if ((operations++ & 31) == 0) { cancellationToken.ThrowIfCancellationRequested(); }
            }
        }
        finally
        {
            ReleaseSelectMemory(ref sortedBytes); ReleaseSelectMemory(ref keyBytes);
        }
    }

    private static HashSet<int>? OutputSlots(IReadOnlyDictionary<SqlExpression, int>? orderByProjections)
        => orderByProjections is null ? null : new HashSet<int>(orderByProjections.Values);

    private static bool[] AllShared(int columns)
    {
        var shared = new bool[columns];
        Array.Fill(shared, true);
        return shared;
    }

    private static IEnumerable<object?[]> RowValues(IEnumerable<(SqlRowId Row, object?[] Values)> rows)
    {
        foreach (var row in rows) { yield return row.Values; }
    }

    // Every relation read takes its table locks in the order of the object ids, once per table.
    private static List<SqlCatalogTable> TablesInLockOrder(IReadOnlyList<SqlRelationBinding> bindings)
    {
        var tables = new List<SqlCatalogTable>(bindings.Count);
        for (int i = 0; i < bindings.Count; i++)
        {
            if (bindings[i].Source.Table is { } table) { tables.Add(table); }
        }
        return SortForLocking(tables);
    }

    private static List<SqlCatalogTable> SortForLocking(List<SqlCatalogTable> tables)
    {
        var distinct = new List<SqlCatalogTable>(tables.Count);
        foreach (var table in tables)
        {
            int position = distinct.Count;
            while (position > 0 && distinct[position - 1].ObjectId > table.ObjectId) { position--; }
            if (position == 0 || distinct[position - 1].ObjectId != table.ObjectId) { distinct.Insert(position, table); }
        }
        return distinct;
    }

    /// <summary>Hashes each projected string with exactly the collation used for its equality.</summary>
    private List<object?[]> Deduplicate(List<object?[]> rows, IReadOnlyList<SqlProjection> projections,
        SqlExpressionEvaluator evaluator, CancellationToken cancellationToken, Collation[]? collations, SqlWindowMemory? windowMemory)
    {
        SqlSelectMemory seenBytes = default;
        try
        {
            _definitions.ObserveSelectRetention?.Invoke("distinct", false, rows.Count);
            long scratch = windowMemory is null ? 0 : 128L + 32L * projections.Count + 64L * rows.Count;
            windowMemory?.Reserve(scratch);
            try
            {
                var seen = new HashSet<object?[]>(new GroupKeyComparer(collations ?? projections
                    .MapToArray(projection => projection.Collation.Resolve(evaluator.SubqueryValues))));
                int count = 0;
                for (int i = 0; i < rows.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var row = rows[i];
                    if (!seen.Contains(row))
                    {
                        if (windowMemory is null) { RetainSelectRow(ref seenBytes, row, overhead: 64); }
                        seen.Add(row); rows[count++] = row;
                    }
                }
                rows.RemoveRange(count, rows.Count - count);
                return rows;
            }
            finally { windowMemory?.Release(scratch); }
        }
        finally { ReleaseSelectMemory(ref seenBytes); }
    }

    private static Collation[] CaptureProjectionCollations(IReadOnlyList<SqlProjection> projections,
        SqlExpressionEvaluator evaluator, Collation[]? collations, CancellationToken cancellationToken)
    {
        bool first = collations is null;
        collations ??= new Collation[projections.Count];
        for (int i = 0; i < projections.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (first || !projections[i].Collation.IsFixed)
            {
                collations[i] = projections[i].Collation.Resolve(evaluator.SubqueryValues);
            }
        }
        return collations;
    }

    // ── DML ────────────────────────────────────────────────────────────
    //
    // Write statements execute in two phases (area DESIGN §3.8 step 3):
    //
    //   Phase 1 (no physical bracket): seek or scan through the statement snapshot,
    //   collect targets, and acquire locks through the lock manager — an
    //   IntentExclusive lock on the table, then an Exclusive lock per target
    //   row (keyed by the version's row name, the same identity the
    //   version-store ledger uses). Lock waits are asynchronous, honor the
    //   session's cancellation token, and are where deadlocks are detected
    //   (the requester whose wait would close a cycle aborts).
    //
    //   Phase 2 (the coordinator's gated apply bracket): re-validate each
    //   target against its CURRENT stamps — the latest-state check under the
    //   exclusive lock, the B+Tree uniqueness-discipline precedent; a
    //   snapshot-only check here would admit write skew. A target tombstoned
    //   by a concurrently COMMITTED transaction is a write-write conflict
    //   (first-updater-wins): the session begins the statement again or fails
    //   it (SqlDatabaseSession.BeginAgain.cs); a tombstone from
    //   a transaction that rolled back was already cleared by its undo before
    //   its locks released, so the re-validation passes. Then apply: inserts
    //   and new update-versions stamp the writer, tombstones stamp the
    //   deleter, and every effect is recorded in the version-store ledger so
    //   rollback can undo it logically.

    private Task<DatabaseResult> ExecuteInsertAsync(SqlInsertPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
        => SqlSequenceExecution.Current is not null || plan.Overriding != Language.SqlIdentityOverride.None
            ? ExecuteSequenceInsertAsync(plan, statement, cancellationToken)
            : ExecutePlainInsertAsync(plan, statement, cancellationToken);

    private async Task<DatabaseResult> ExecutePlainInsertAsync(SqlInsertPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        // A VALUES row has no columns in scope: the planner rejects column references (#1165) and
        // binds the values with no columns in scope, so no reference can resolve to an ordinal the
        // empty row they are evaluated against does not have.
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        var values = new List<object?[]>(plan.Rows.Count);
        foreach (var valueRow in plan.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = new object?[valueRow.Length];
            for (int i = 0; i < row.Length; i++)
            {
                if (valueRow[i].Kind != SqlBoundExpressionKind.DefaultItem)
                {
                    if (_subqueryValues?.PrepareDmlValues == true)
                    {
                        await PrepareDmlValueAsync(valueRow[i], row, statement, cancellationToken).ConfigureAwait(false);
                    }
                    row[i] = evaluator.Evaluate(valueRow[i], Array.Empty<object?>(), copySharedBinary: true);
                }
            }
            values.Add(row);
        }
        return await ExecuteInsertRowsAsync(plan.Table, plan.TargetOrdinals, values, statement, cancellationToken, plan.Returning, plan.Rows, plan.OnConflict).ConfigureAwait(false);
    }

    private Task<DatabaseResult> ExecuteUpdateAsync(SqlUpdatePlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
        => HasUpdateActions(plan.Table, plan.Assignments)
            ? ExecuteReferentialUpdateAsync(plan, statement, cancellationToken)
            : plan.Source is null ? ExecutePlainUpdateAsync(plan, statement, cancellationToken)
                : ExecuteJoinedUpdateAsync(plan, statement, cancellationToken);

    private async Task<DatabaseResult> ExecutePlainUpdateAsync(SqlUpdatePlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        await AcquireReferenceIntentLocksAsync(plan.Table, statement, cancellationToken, assignments: plan.Assignments).ConfigureAwait(false);
        if (HasUpdateActions(plan.Table, plan.Assignments))
        { return await ExecuteReferentialUpdateAsync(plan, statement, cancellationToken).ConfigureAwait(false); }
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        using var targets = new SqlDmlTargets();

        // Fully drain and dispose the candidate cursor before row-lock waits or writes.
        // This also prevents Halloween revisits when SET moves an index key.
        foreach (var row in EnumerateRows(new(plan.Table), plan.Access, statement, cancellationToken))
        {
            await PrepareSubqueriesAsync(plan.Where, row.Values, statement, cancellationToken).ConfigureAwait(false);
            if (evaluator.Matches(plan.Where, row.Values)) { AddTarget(targets, row, plan, statement, cancellationToken); }
        }
        try
        {
            return targets.Batches is null
                ? await UpdateRowsAsync(plan, targets, evaluator, statement, cancellationToken).ConfigureAwait(false)
                : await WriteBatchesAsync(plan, plan.Table, targets, evaluator, statement, cancellationToken).ConfigureAwait(false);
        }
        catch when (statement.Transaction.State != TransactionState.Active)
        {
            // A host rollback can end the transaction during a lock wait. Later grants have no other owner.
            statement.Coordinator.LockManager.ReleaseAll(statement.Transaction.Sequence);
            throw;
        }
    }

    // Writes the rows of one bracket: all rows of the statement, or as many of a batch as fit.
    private async ValueTask<DatabaseResult> UpdateRowsAsync(SqlUpdatePlan plan, SqlDmlTargets targets, SqlExpressionEvaluator evaluator,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var batches = targets.Batches;
        var indexes = GetLiveIndexes(plan.Table, statement);
        var returned = plan.Returning is null ? null
            : batches is null ? new List<object?[]>(targets.Count) : batches.Returned ??= [];
        var replacements = batches?.TakeComputed()
            ?? new List<(SqlRowId Row, object?[] OldValues, object?[] NewValues, byte[] NewVersion)>(targets.Count);
        var bound = _definitions.Get(plan.Table, cancellationToken);
        long largeBytes = 0;
        foreach (var replacement in replacements) { largeBytes += LargeImageBytes(plan.Table, replacement.NewVersion); }
        // A new row that moves large values is charged three times its size.
        long largeLimit = batches is null ? _definitions.StatementMemoryBudget / 12 : LargeBatchBytes;

        // Only the columns the statement sets are assigned their domain (phase E3): listed once, not per row.
        int[]? assigned = bound.Domains.Count > 0 ? plan.Assignments.MapToArray(static assignment => assignment.Ordinal) : null;
        for (int i = replacements.Count; i < targets.Count; i++)
        {
            if (largeBytes >= largeLimit)
            {
                // The rows that are left start the next batch.
                if (batches is not null) { break; }
                if (targets.IsWhole || KeepsEveryRow(plan, statement, cancellationToken)) { largeLimit = long.MaxValue; }
                else
                {
                    // Few rows grew too large for one bracket. Those computed so far are the first batch.
                    StartBatches(targets, plan, statement, cancellationToken);
                    targets.Batches!.Computed = replacements;
                    targets.Batches.HasReadRows = true;
                    return await WriteBatchesAsync(plan, plan.Table, targets, evaluator, statement, cancellationToken).ConfigureAwait(false);
                }
            }

            var (rowId, values) = targets[i];
            using var rowScope = SqlSequenceExecution.Current?.BeginRow();
            cancellationToken.ThrowIfCancellationRequested();
            var updated = (object?[])values.Clone();

            foreach (var (ordinal, expression) in plan.Assignments)
            {
                // A bracket stages its write set before it applies it, and a statement whose SET reads
                // the table has one bracket. Child scans still see the original rows and index entries,
                // including versions from earlier statements.
                if (_subqueryValues?.PrepareDmlValues == true)
                {
                    await PrepareDmlValueAsync(expression, values, statement, cancellationToken).ConfigureAwait(false);
                }
                // Assignments evaluate against the ORIGINAL row (SQL semantics).
                updated[ordinal] = expression.Kind == SqlBoundExpressionKind.DefaultItem
                    ? ResolveColumnDefault(plan.Table, ordinal, bound.DefaultValues[ordinal], statement, cancellationToken)
                    : CoerceInput(evaluator.Evaluate(expression, values, copySharedBinary: true), plan.Table, ordinal);
            }

            if (bound.Generated is not null) { ComputeGenerated(bound, updated, evaluator); }
            if (assigned is not null)
            {
                CheckDomains(bound, updated, evaluator, assigned);
            }

            byte[] image = ReserveVersion(plan.Table, updated, statement);
            largeBytes += LargeImageBytes(plan.Table, image);
            replacements.Add((rowId, values, updated, image));
        }

        // Row locks come before the constraint reads, not after them: the
        // incoming-reference check below reads child tables in latest state, and
        // that is only sound while this statement holds the exclusive lock on
        // every row whose key it might be changing (the referential-locking note
        // in SqlPlanExecutor.Constraints.cs).
        // Batches locked every row of the statement before the first one was written.
        if (batches is null)
        {
            await AcquireRowWriteLocksAsync(statement, plan.Table, targets, cancellationToken).ConfigureAwait(false);
        }

        var references = new List<SqlParentReference>();
        var pendingUpdates = batches is null && NeedsEveryNewRow(plan, statement, cancellationToken)
            ? BuildConstraintUpdates(plan.Table, replacements,
                static row => (row.Row, row.OldValues, row.NewValues), plan.Assignments)
            : null;
        try
        {
            foreach (var replacement in replacements)
            {
                ValidateParentUpdate(plan.Table, replacement.OldValues, replacement.NewValues, statement, cancellationToken, updates: pendingUpdates);
            }

            ValidateRows(plan.Table, replacements.ConvertAll(static row => row.NewValues), statement, cancellationToken,
                references: references, updates: pendingUpdates, ownRows: batches is not null);
        }
        catch (SqlConstraintViolationException violation) when (violation.ConstraintKind == "FOREIGN KEY")
        {
            // The statement read its rows under its snapshot. Where another transaction replaced
            // one since, that is a write conflict: its new version can satisfy the constraint.
            foreach (var replacement in replacements)
            {
                EnsureWriteVersion(plan.Table, replacement.Row, replacement.OldValues, statement);
            }
            throw;
        }
        await AcquireParentRowLocksAsync(references, statement, cancellationToken).ConfigureAwait(false);

        // A reassigned foreign key releases the row's old parent as well as taking
        // on the new one, so the old parent row needs the same shared lock. Keys
        // the statement leaves alone are already covered by the locks above.
        var released = new List<SqlParentReference>();
        CollectReleasedReferences(plan.Table, replacements.ConvertAll(row => row.OldValues), released, statement, cancellationToken,
            changed: (reference, index) => reference.ChildKey.Ordinals.Exists(ordinal =>
            {
                return !ValuesEqual(replacements[index].NewValues[ordinal], replacements[index].OldValues[ordinal]);
            }));
        await AcquireParentRowLocksAsync(released, statement, cancellationToken, validate: false).ConfigureAwait(false);

        // Unique key locks after the row locks (the lock-ordering rule): both the
        // old key (its entry is tombstoned) and the new key (its entry is
        // inserted) of every unique index.
        var uniqueKeyHashes = new List<ulong>();
        foreach (var (_, oldValues, newValues, _) in replacements)
        {
            CollectUniqueKeyHashes(indexes, plan.Table, oldValues, uniqueKeyHashes, cancellationToken);
            ValidateIndexKeysAndCollectUniqueHashes(indexes, plan.Table, newValues, uniqueKeyHashes, cancellationToken);
        }

        await AcquireUniqueKeyLocksAsync(statement, plan.Table.ObjectId, uniqueKeyHashes, cancellationToken).ConfigureAwait(false);

        if (HasSequenceProjection(plan.Returning))
        {
            foreach (var replacement in replacements)
            { returned!.Add(ProjectReturning(replacement.NewValues, plan.Returning!, evaluator, cancellationToken)); }
        }

        try
        {
            var result = await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
            {
                await RemoveUpdatesAsync(statement, bracket, plan.Table, indexes, replacements, cancellationToken).ConfigureAwait(false);
                int applied = 0;
                foreach (var (rowId, oldValues, newValues, newVersion) in replacements)
                {
                    var place = await AddVersionAsync(statement, bracket, plan.Table, newVersion, newValues, cancellationToken,
                        (rowId, oldValues), batches?.Indexes ?? indexes, checkCancellation: (applied++ & 63) == 0).ConfigureAwait(false);
                    batches?.NewPlaces?.AddPrepared(plan.Table, place, newVersion, cancellationToken);
                    if (returned is not null && !HasSequenceProjection(plan.Returning)) { returned.Add(ProjectReturning(newValues, plan.Returning!, evaluator, cancellationToken)); }
                }

                if (batches is not null) { return new SqlQueryResult(DatabaseResultStatus.Success, replacements.Count); }
                return await statement.PrepareResultAsync(returned is null ? new SqlQueryResult(DatabaseResultStatus.Success, replacements.Count)
                    : MaterializeProjected(plan.Returning!, returned, replacements.Count), cancellationToken).ConfigureAwait(false);
            }, durable: false, cancellationToken).ConfigureAwait(false);
            if (batches is not null)
            {
                batches.Written += replacements.Count;
                if (largeBytes != 0) { foreach (var replacement in replacements) { ReleaseStagedRow(statement, plan.Table, replacement.NewVersion); } }
                targets.Complete(replacements.Count);
            }
            return result;
        }
        catch (IndexUniqueViolationException exception)
        {
            throw TranslateUniqueViolation(plan.Table, exception);
        }
    }

    // Release every replaced unique mapping before inserting replacements so two rows
    // can trade keys. A joined update has already checked the writers in its associations.
    private async ValueTask RemoveUpdatesAsync(SqlStatementContext statement, StorageTransaction bracket, SqlCatalogTable table,
        List<SqlLiveIndex> indexes, List<(SqlRowId Row, object?[] OldValues, object?[] NewValues, byte[] NewVersion)> replacements,
        CancellationToken cancellationToken)
    {
        int applied = 0;
        foreach (var (row, oldValues, newValues, newVersion) in replacements)
        {
            if ((applied++ & 63) == 0) { cancellationToken.ThrowIfCancellationRequested(); }
            EnsureWriteVersion(table, row, oldValues, statement);
            await RemoveVersionAsync(statement, bracket, table, row, oldValues, cancellationToken,
                (newVersion, newValues), indexes).ConfigureAwait(false);
        }
    }

    private async Task<DatabaseResult> ExecuteDeleteAsync(SqlDeletePlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var locks = statement.Coordinator.LockManager;
        var statementMark = plan.Source is not null && statement.Metrics.JoinedDmlStatement is { } scope
            ? scope.Mark : locks.MarkStatement(statement.Transaction.Sequence);
        Dictionary<SqlRowId, DmlAssociation>? associations = null;
        var retryMark = statementMark;
        const int retainedWaitThreshold = 3;
        int refusals = 0;
        using var targets = new SqlDmlTargets();
        try
        {
            while (true)
            {
                try
                {
                    // Back-off can release the source grants. Take them again but retain
                    // the original joined rows, including any volatile expressions.
                    if (plan.Source is not null)
                    {
                        await AcquireDmlSourceIntentLocksAsync(statement.Metrics.JoinedDmlStatement?.Plan ?? plan.Source.Associations,
                            statement, cancellationToken, cascade: true).ConfigureAwait(false);
                    }
                    await AcquireReferenceIntentLocksAsync(plan.Table, statement, cancellationToken, outgoing: false, cascade: true).ConfigureAwait(false);
                    var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken,
                        plan.Source is null ? null : AllShared(plan.Source.Associations.Columns.Count));

                    if (plan.Source is not null)
                    {
                        targets.Restart(isWhole: true);
                        associations ??= await CollectDmlAssociationsAsync(plan.Source, statement, cancellationToken, rejectMultiple: false).ConfigureAwait(false);
                        foreach (var match in associations.Values) { targets.Add((match.Row, match.TargetValues)); }
                    }
                    else
                    {
                        // Only an action or a self-reference extends the walk beyond the targets.
                        bool walks = _catalog.HasDeleteActions(plan.Table) || RefersToItself(plan.Table);
                        targets.Restart(isWhole: walks);
                        foreach (var row in EnumerateRows(new(plan.Table), plan.Access, statement, cancellationToken))
                        {
                            await PrepareSubqueriesAsync(plan.Where, row.Values, statement, cancellationToken).ConfigureAwait(false);
                            if (evaluator.Matches(plan.Where, row.Values)) { AddTarget(targets, row, plan, statement, cancellationToken); }
                        }
                        if (targets.Batches is not null)
                        {
                            return await WriteBatchesAsync(plan, plan.Table, targets, evaluator, statement, cancellationToken).ConfigureAwait(false);
                        }
                        if (!walks) { return await DeleteRowsAsync(plan, targets, evaluator, statement, cancellationToken).ConfigureAwait(false); }
                    }

                    // Lock the directly targeted rows as one sorted batch before the cascade
                    // walk reads any child table: a parent row must be exclusively locked
                    // before its incoming references are read in latest state. The walk locks
                    // each row it discovers the same way, in discovery order — a transitive
                    // closure cannot be pre-sorted, so referential waits rely on the lock
                    // manager's deadlock detection rather than on a global ordering.
                    await AcquireRowWriteLocksAsync(statement, plan.Table, targets, cancellationToken, cascade: true).ConfigureAwait(false);

                    using var attempt = _catalog.HasDeleteActions(plan.Table)
                        ? statement.Metrics.BeginReferentialAttempt(_definitions.StatementMemoryBudget) : null;
                    var returned = plan.Returning is null ? null : new List<object?[]>(targets.Count);
                    var returningTargets = plan.Returning is null ? null : new HashSet<SqlRowId>(targets.Count);
                    if (returningTargets is not null)
                    {
                        foreach (var target in targets) { returningTargets.Add(target.Row); }
                    }
                    var deletions = new Dictionary<(ulong ObjectId, SqlRowId Row), SqlConstraintDelete>();
                    var scannedTables = new HashSet<ulong>();
                    var released = new List<SqlParentReference>();
                    foreach (var target in targets)
                    {
                        await CollectCascadeDeletesAsync(plan.Table, target.Row, target.Values, deletions, scannedTables, released,
                            statement, cancellationToken).ConfigureAwait(false);
                    }

                    // Every deleted row releases the references it held; the shared locks are
                    // what make a concurrent parent delete wait for this transaction to decide
                    // instead of reading the tombstones as absence.
                    await AcquireParentRowLocksAsync(released, statement, cancellationToken, validate: false, cascade: true).ConfigureAwait(false);

                    var updates = await CollectReferentialUpdatesAsync(deletions, scannedTables, statement, cancellationToken).ConfigureAwait(false);
                    ValidateRestrictedDeletes(deletions, updates, statement, cancellationToken);
                    await LockConstraintDeletesAsync(deletions.Values, statement, cancellationToken).ConfigureAwait(false);
                    if (HasSequenceProjection(plan.Returning))
                    {
                        foreach (var deletion in deletions.Values)
                        {
                            if (deletion.Table.ObjectId == plan.Table.ObjectId && returningTargets!.Contains(deletion.Row))
                            { returned!.Add(ProjectReturning(associations is null ? deletion.Values : associations[deletion.Row].Values, plan.Returning!, evaluator, cancellationToken)); }
                        }
                    }
                    return await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
                    {
                        targets.HasWritten = true;
                        // Revalidate every target before applying anything. The bracket makes all
                        // tombstones, versions and index changes one rollback unit.
                        if (associations is not null) { RecheckDmlTargets(plan.Table, associations, statement, cancellationToken); }
                        foreach (var update in updates.Values)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            EnsureWriteVersion(update.Table, update.Row, update.OldValues, statement);
                        }
                        int applied = 0;
                        foreach (var deletion in deletions.Values)
                        {
                            if ((applied++ & 63) == 0) { cancellationToken.ThrowIfCancellationRequested(); }
                            EnsureWriteVersion(deletion.Table, deletion.Row, deletion.Values, statement);
                            await RemoveVersionAsync(statement, bracket, deletion.Table, deletion.Row, deletion.Values,
                                cancellationToken).ConfigureAwait(false);
                            if (returned is not null && !HasSequenceProjection(plan.Returning) && deletion.Table.ObjectId == plan.Table.ObjectId &&
                                returningTargets!.Contains(deletion.Row))
                            {
                                returned.Add(ProjectReturning(associations is null ? deletion.Values : associations[deletion.Row].Values, plan.Returning!, evaluator, cancellationToken));
                            }
                        }
                        await ReplaceConstraintVersionsAsync(updates, statement, bracket, cancellationToken).ConfigureAwait(false);
                        return await statement.PrepareResultAsync(returned is null ? new SqlQueryResult(DatabaseResultStatus.Success, targets.Count)
                            : MaterializeProjected(plan.Returning!, returned, targets.Count), cancellationToken).ConfigureAwait(false);
                    }, durable: false, cancellationToken).ConfigureAwait(false);
                }
                catch (SqlCascadeLockRetry refused)
                {
                    // Bound release/restart starvation on a hot parent. From the third
                    // refusal onward, retain the closure and queue normally; hard cycles
                    // still fail through AcquireAsync's deadlock detector.
                    if (refusals < retainedWaitThreshold) { refusals++; }
                    if (refusals < retainedWaitThreshold) { locks.ReleaseSince(retryMark); }
                    await locks.AcquireAsync(statement.Transaction.Sequence, refused.Resource, refused.Mode, cancellationToken).ConfigureAwait(false);
                    // Keep every waited grant across future back-offs. Releasing it permits
                    // contenders to hand the same row back and forth forever (#1668).
                    retryMark = locks.MarkStatement(statement.Transaction.Sequence);
                    statement.References.ClearAfterCascadeRetry();
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
        catch (SqlDefinitionChangedException) { throw; }
        catch when (!targets.HasWritten && !_storage.IsOffline)
        {
            // Unwritten failures release even the retained wait grants. Previous
            // statements and their upgrades survive; an offline owner keeps all locks.
            locks.ReleaseSince(statementMark);
            throw;
        }
    }

    // Deletes the rows of one bracket of a table that no action and no self-reference extends: all rows
    // of the statement, or one batch. Nothing is written before the last lock, so the statement can
    // give its locks back and start over; a batch waits for them instead, because earlier ones are written.
    private async ValueTask<DatabaseResult> DeleteRowsAsync(SqlDeletePlan plan, SqlDmlTargets targets, SqlExpressionEvaluator evaluator,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var table = plan.Table;
        var batches = targets.Batches;
        bool cascade = batches is null;
        var returned = plan.Returning is null ? null
            : batches is null ? new List<object?[]>(targets.Count) : batches.Returned ??= [];

        // The rows are locked before their incoming references are read in latest state.
        if (batches is null)
        {
            await AcquireRowWriteLocksAsync(statement, table, targets, cancellationToken, cascade).ConfigureAwait(false);
        }
        if (targets.Count != 0)
        {
            EnsureCurrentDefinition(table);
            await AcquireReferenceIntentLocksAsync(table, statement, cancellationToken, cascade: cascade).ConfigureAwait(false);

            // Every deleted row releases the references it held; the shared locks are
            // what make a concurrent parent delete wait for this transaction to decide
            // instead of reading the tombstones as absence.
            if (table.Constraints.Exists(static constraint => constraint.Kind == SqlCatalogConstraintKind.Reference))
            {
                var released = new List<SqlParentReference>();
                CollectReleasedReferences(table, targets.ConvertAll(static row => row.Values), released, statement, cancellationToken);
                await AcquireParentRowLocksAsync(released, statement, cancellationToken, validate: false, cascade: cascade).ConfigureAwait(false);
            }
            ValidateParentDeletes(table, targets, statement, cancellationToken);

            var hashes = new List<ulong>();
            var live = GetLiveIndexes(table, statement);
            foreach (var (_, values) in targets) { CollectUniqueKeyHashes(live, table, values, hashes, cancellationToken); }
            await AcquireUniqueKeyLocksAsync(statement, table.ObjectId, hashes, cancellationToken, cascade).ConfigureAwait(false);
        }
        if (HasSequenceProjection(plan.Returning))
        {
            foreach (var (_, values) in targets) { returned!.Add(ProjectReturning(values, plan.Returning!, evaluator, cancellationToken)); }
        }

        int count = targets.Count;
        var result = await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
        {
            targets.HasWritten = true;
            var indexes = GetLiveIndexes(table, statement);
            int applied = 0;
            foreach (var (rowId, values) in targets)
            {
                if ((applied++ & 63) == 0) { cancellationToken.ThrowIfCancellationRequested(); }
                EnsureWriteVersion(table, rowId, values, statement);
                await RemoveVersionAsync(statement, bracket, table, rowId, values, cancellationToken, indexes: indexes).ConfigureAwait(false);
                if (returned is not null && !HasSequenceProjection(plan.Returning)) { returned.Add(ProjectReturning(values, plan.Returning!, evaluator, cancellationToken)); }
            }
            if (batches is not null) { return new SqlQueryResult(DatabaseResultStatus.Success, count); }
            return await statement.PrepareResultAsync(returned is null ? new SqlQueryResult(DatabaseResultStatus.Success, count)
                : MaterializeProjected(plan.Returning!, returned, count), cancellationToken).ConfigureAwait(false);
        }, durable: false, cancellationToken).ConfigureAwait(false);
        if (batches is not null)
        {
            batches.Written += count;
            targets.Complete(count);
        }
        return result;
    }

    // The children of a deleted row are in other tables here, so the statement removes none of them.
    private void ValidateParentDeletes(SqlCatalogTable table, SqlDmlTargets targets, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var incoming = IncomingReferences(table, statement, cancellationToken);
        if (incoming.Count == 0) { return; }
        foreach (var (rowId, values) in targets)
        {
            for (int i = 0; i < incoming.Count; i++)
            {
                var (child, constraint) = incoming[i];
                if (constraint.OnDelete != SqlCatalogReferentialAction.Restrict && !CheckRemovedKey(constraint, constraint.OnDelete, statement)) { continue; }
                var keys = incoming[i].ParentKey.Read(values);
                if (!keys.HasNull() && HasRow(FindConstraintRows(incoming[i].ChildKey, keys, statement, cancellationToken,
                    IncomingSnapshot(incoming[i], statement), HeldSnapshot(incoming[i], statement))))
                {
                    // The children of a row that another transaction replaced can belong to the new version.
                    EnsureWriteVersion(table, rowId, values, statement);
                    throw Violation(child, constraint, keys);
                }
            }
        }
    }

    // One row needs no order, and most statements write one.
    private static async ValueTask AcquireRowWriteLocksAsync(SqlStatementContext statement, SqlCatalogTable table, SqlDmlTargets targets,
        CancellationToken cancellationToken, bool cascade = false)
    {
        if (targets.Count != 1)
        {
            await AcquireRowWriteLocksAsync(statement, table, targets.ConvertAll(static target => target.Row), cancellationToken, cascade).ConfigureAwait(false);
            return;
        }
        var row = targets[0].Row;
        await AcquirePreparationLockAsync(statement, LockResource.Object(table.ObjectId), LockMode.IntentExclusive, cascade, cancellationToken).ConfigureAwait(false);
        await AcquirePreparationLockAsync(statement, SqlRowVersions.Lock(table, row), LockMode.Exclusive, cascade,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Phase-one lock acquisition for a write statement: IntentExclusive on the
    /// table, then Exclusive per target row in unsigned row name order.
    /// Locks belong to the transaction and release as a set at commit/rollback
    /// (two-phase locking); deadlocks surface here as the lock manager's
    /// requester-closes-cycle abort.
    /// </summary>
    private static async ValueTask AcquireRowWriteLocksAsync(
        SqlStatementContext statement,
        SqlCatalogTable table,
        List<SqlRowId> targets,
        CancellationToken cancellationToken, bool cascade = false)
    {
        await AcquirePreparationLockAsync(statement, LockResource.Object(table.ObjectId), LockMode.IntentExclusive, cascade, cancellationToken).ConfigureAwait(false);

        // Callers pass a separate list so sorting the locks leaves the write order alone.
        targets.Sort();
        foreach (var row in targets)
        {
            await AcquirePreparationLockAsync(statement, SqlRowVersions.Lock(table, row), LockMode.Exclusive, cascade, cancellationToken).ConfigureAwait(false);
        }
    }

    // ── Secondary-index maintenance ────────────────────────────────────
    //
    // Lock-ordering rule (keep it consistent across INSERT/UPDATE/DELETE so
    // cycles stay detectable and rare): a write statement acquires, in phase
    // one and in deterministic order,
    //
    //   1. the table's IntentExclusive object lock,
    //   2. its target rows' Exclusive locks, sorted by row name,
    //   3. its unique-index key locks, sorted by key hash (deduplicated).
    //
    // ON CONFLICT is the second deliberate exception (beside the cascade walk):
    // proposal unique keys precede live-row arbitration. Row locks use TryAcquire:
    // contention releases all grants since the latest statement mark, waits through AcquireAsync,
    // keeps the wait grant (a new mark follows it, so later back-offs never release it), then
    // restarts the whole unapplied arbitration (#1668). A failed upsert releases everything it
    // took after the statement's first mark before it rethrows; nothing has been applied yet.
    // Replacement keys follow successfully locked conflict rows. Pre-statement grants
    // (including upgrades) survive; reversed multi-row key acquisition can still deadlock.
    //
    // The B+Tree re-acquires the key lock inside the apply gate — a same-owner
    // re-grant that completes synchronously — so no lock wait can ever happen
    // while the apply gate is held (a wait there would be invisible to the lock
    // manager's deadlock detection). Non-unique indexes take no key locks at
    // all. Key locks and row locks share the Entry resource space (a hash could
    // collide with a row name); a collision only over-locks, and the
    // class ordering above keeps acquisition order globally consistent.

    /// <summary>
    /// Resolves a column name to its ordinal (case-insensitive, SQL identifier
    /// rules). Index key columns are validated at plan/DDL time, so a miss here
    /// is a programming error surfaced loudly.
    /// </summary>
    internal static int FindColumnOrdinal(SqlCatalogTable table, string columnName)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (string.Equals(table.Columns[i].Name, columnName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new SqlExecutionException("CS01015", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ColumnNameMissing, table.Schema, table.Name, columnName));
    }

    /// <summary>
    /// Resolves the table's registered indexes to their live trees and key
    /// ordinals for one statement.
    /// </summary>
    private List<SqlLiveIndex> GetLiveIndexes(SqlCatalogTable table, SqlStatementContext statement)
    {
        if (!_definitions.CurrentGenerationMatches) { CheckStaleIndexPredicates(table); }
        var cached = statement.References.LiveIndexes;
        if (cached.TryGetValue(table, out var found)) { return found; }
        statement.Metrics.LiveIndexBuilds++;
        if (table.ClusteredIndex is { } main) { _ = MainTree(table, main); }
        var metadataList = table.AllIndexes(_catalog.GetIndexes(table.ObjectId));

        var result = new List<SqlLiveIndex>(metadataList.Count);

        foreach (var metadata in metadataList)
        {
            if (metadata.Posting is not null)
            {
                if (!_indexManager.TryGetPosting(table.ObjectId, metadata.Name, out var posting))
                { throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.PostingIndexUnavailable); }
                result.Add(new SqlLiveIndex(metadata, posting, _definitions.Get(table).GetKey(metadata.ColumnNames).Ordinals));
                continue;
            }
            BTreeIndex index;
            if (metadata.IsRowNumber) { index = RowNumberTree(table); }
            else if (!_indexManager.TryGetIndex(table.ObjectId, metadata.Name, out index))
            {
                throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.WriteIndexUnavailable, metadata.Name, table.Schema, table.Name));
            }

            int[] ordinals = metadata.IsRowNumber ? [] : _definitions.Get(table).GetKey(metadata.ColumnNames).Ordinals;

            if (metadata.Predicate is not null && _definitions.GetIndexPredicate(table, metadata) is SqlBoundFailure unresolved)
            { unresolved.Raise(); }
            result.Add(new SqlLiveIndex(metadata, index, ordinals, table.ClusteredIndex is null
                ? BTreeRecordVersionIndex.Create(index) : BTreeEntryUndo.Create(index)));
        }

        cached.Add(table, result);
        return result;
    }

    private bool MatchesIndex(SqlCatalogTable table, SqlCatalogIndex index, object?[] values, bool prepared = false,
        CancellationToken cancellationToken = default, bool record = true)
    {
        if (index.Predicate is null) { return true; }
        var indexes = _preparedIndexRows.GetValue(this, static _ => new());
        if (!indexes.TryGetValue((table, index), out var membership))
        {
            if (prepared) { throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.PartialPredicateUnprepared); }
            membership = (_definitions.GetIndexPredicate(table, index, cancellationToken),
                ExecutionEvaluator(null, cancellationToken, containsLike: true), new());
            indexes.Add((table, index), membership);
        }
        if (prepared)
        {
            return membership.Rows.TryGetValue(values, out bool found) ? found
                : throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.PartialPredicateUnprepared);
        }
        bool matches = membership.Evaluator.Matches(membership.Predicate, values);
        if (record) { membership.Rows[values] = matches; }
        return matches;
    }

    private void ForgetIndexRows(object?[][] rows)
    {
        if (!_preparedIndexRows.TryGetValue(this, out var indexes)) { return; }
        foreach (var membership in indexes.Values)
        { foreach (var values in rows) { membership.Rows.Remove(values); } }
    }

    private static bool PartialNullKey(SqlCatalogIndex index, int[] ordinals, object?[] values)
    {
        if (index.Predicate is null || !index.IsUnique) { return false; }
        foreach (int ordinal in ordinals) { if (values[ordinal] is null) { return true; } }
        return false;
    }

    /// <summary>
    /// Builds an index key from a row's values: one order-preserving component
    /// per key column, transformed under the column's effective collation and
    /// temporal identity. Each component applies its declared direction and NULL
    /// placement before concatenation.
    /// </summary>
    private IndexKey BuildIndexKeyUnchecked(SqlCatalogTable table, int[] keyOrdinals, object?[] values, IReadOnlyList<SqlCatalogIndexKeyOrder>? keyOrders = null)
    {
        var key = new IndexKey(SqlIndexKeyEncoding.EncodeKey(new DatabaseKeyWriter(), table, keyOrders, keyOrdinals,
            values, keyOrdinals, _catalog.DefaultCollation));
        IndexKeyBuilt?.Invoke(key);
        return key;
    }

    /// <summary>
    /// Builds and validates a key that will be written, including during index construction.
    /// Locking, lookups and tombstones use the unchecked builder so old values and
    /// discarded conflict proposals never fail a write-size check.
    /// </summary>
    private IndexKey BuildIndexKey(SqlCatalogTable table, int[] keyOrdinals, object?[] values, IReadOnlyList<SqlCatalogIndexKeyOrder>? keyOrders = null)
    {
        var key = BuildIndexKeyUnchecked(table, keyOrdinals, values, keyOrders);
        if (key.Length > BTreeIndex.MaxKeyLength)
        {
            throw SqlEvaluationException.IndexKeyTooLarge($"{table.Schema}.{table.Name}", key.Length, BTreeIndex.MaxKeyLength);
        }
        return key;
    }

    private IndexKey ClusteringKey(SqlCatalogTable table, SqlIndexColumns layout, object?[] values)
        => BuildIndexKey(table, layout.Keys, values, layout.Index.KeyOrders);

    private byte[] EncodeVersion(SqlCatalogTable table, object?[] values, SqlStatementContext statement)
    {
        if (table.ClusteredIndex is not { } main) { return SqlRowCodec.Encode(table, values, statement.Transaction.Sequence); }
        var layout = _definitions.Get(table).GetIndex(main);
        return SqlRowCodec.Encode(table, values, statement.Transaction.Sequence, layout, ClusteringKey(table, layout, values));
    }

    private byte[] PrepareInsert(SqlCatalogTable table, SqlBoundTable bound, object?[] values,
        SqlStatementContext statement, SqlInsertBatch? batch)
    {
        if (table.ClusteredIndex is not { } main)
        { return ReserveStagedRow(statement, SqlRowCodec.Encode(table, values, statement.Transaction.Sequence), batch); }
        var layout = bound.GetIndex(main);
        var image = SqlRowCodec.Encode(table, values, statement.Transaction.Sequence, layout, ClusteringKey(table, layout, values));
        return ReserveStagedRow(statement, image, batch, staged: SqlRowVersions.IsStaged(image));
    }

    private ReadOnlyMemory<byte> EntryPayload(SqlCatalogTable table, SqlCatalogIndex? index, object?[] values,
        int keyBytes, byte[]? prepared = null)
    {
        if (table.ClusteredIndex is not { } main) { return BuildIndexPayload(table, index, values, keyBytes); }
        var key = prepared is null ? ClusteringKey(table, _definitions.Get(table).GetIndex(main), values)
            : SqlRowVersions.ClusteringKey(prepared);
        return SqlRowVersions.SecondaryPayload(table, keyBytes, key,
            BuildIndexPayload(table, index, values, keyBytes, sizeof(ushort) + key.Length));
    }

    // The ordered column vector and its types live in the SQL catalog. Each component
    // uses the row representation, including original CHAR padding, collation-sensitive
    // spelling and temporal offset. MVCC stamps and row reference live in the leaf.
    private ReadOnlyMemory<byte> BuildIndexPayload(SqlCatalogTable table, SqlCatalogIndex? index, object?[] values, int keyBytes, int prefix = 0)
    {
        if (index is null || index.IncludedColumns.Count == 0) { return ReadOnlyMemory<byte>.Empty; }
        var writer = new DatabaseKeyWriter();
        var layout = _definitions.Get(table, default).GetIndex(index);
        foreach (int ordinal in layout.Included)
        {
            SqlRowCodec.AppendValue(writer, table.Columns[ordinal].Type.Type, values[ordinal]);
        }
        const int maxIncludedBytes = 1024;
        if (writer.Length > maxIncludedBytes)
        {
            throw SqlEvaluationException.IndexPayloadTooLarge($"{table.Schema}.{table.Name}", index.Name,
                writer.Length, maxIncludedBytes);
        }
        // A folded key or a compact structural identity can be much shorter
        // than the stored value. Reserve an impossible first tag for the case
        // where the original cannot fit beside a legal named payload.
        int namedBytes = writer.Length;
        foreach (int ordinal in layout.Originals)
        {
            SqlRowCodec.AppendValue(writer, table.Columns[ordinal].Type.Type, values[ordinal]);
            if (writer.Length + prefix > BTreeIndex.MaxPayloadLength(keyBytes))
            {
                var result = new byte[namedBytes + 1];
                writer.WrittenSpan[..namedBytes].CopyTo(result);
                result[namedBytes] = byte.MaxValue;
                return result;
            }
        }
        return writer.ToArray();
    }

    /// <summary>
    /// Collects lock hashes for existing values without validating or building nonunique keys.
    /// </summary>
    private void CollectUniqueKeyHashes(List<SqlLiveIndex> indexes, SqlCatalogTable table, object?[] values, List<ulong> hashes, CancellationToken cancellationToken)
    {
        foreach (var liveIndex in indexes)
        {
            if (liveIndex.Metadata.Posting is not null || liveIndex.Metadata.IsRowNumber) { continue; }
            if (!MatchesIndex(table, liveIndex.Metadata, values, cancellationToken: cancellationToken)) { continue; }
            if (liveIndex.Metadata.IsUnique && !PartialNullKey(liveIndex.Metadata, liveIndex.KeyOrdinals, values))
            {
                hashes.Add(BuildIndexKeyUnchecked(table, liveIndex.KeyOrdinals, values, liveIndex.Metadata.KeyOrders).Hash());
            }
        }
    }

    /// <summary>
    /// Validates every index key before apply and collects the unique keys' lock hashes.
    /// </summary>
    private void ValidateIndexKeysAndCollectUniqueHashes(List<SqlLiveIndex> indexes, SqlCatalogTable table, object?[] values, List<ulong> hashes, CancellationToken cancellationToken)
    {
        foreach (var liveIndex in indexes)
        {
            if (liveIndex.Metadata.Posting is not null || liveIndex.Metadata.IsRowNumber) { continue; }
            if (!MatchesIndex(table, liveIndex.Metadata, values, cancellationToken: cancellationToken)) { continue; }
            var key = BuildIndexKey(table, liveIndex.KeyOrdinals, values, liveIndex.Metadata.KeyOrders);
            if (liveIndex.Metadata.IsUnique && !PartialNullKey(liveIndex.Metadata, liveIndex.KeyOrdinals, values)) { hashes.Add(key.Hash()); }
        }
    }

    /// <summary>
    /// Phase-one acquisition of the statement's unique-index key locks, in
    /// deterministic (sorted, deduplicated) order — after the row locks, per the
    /// lock-ordering rule above.
    /// </summary>
    private static async ValueTask AcquireUniqueKeyLocksAsync(
        SqlStatementContext statement,
        ulong objectId,
        List<ulong> keyHashes,
        CancellationToken cancellationToken, bool cascade = false)
    {
        if (keyHashes.Count == 0)
        {
            return;
        }

        keyHashes.Sort();

        ulong? previous = null;
        foreach (ulong hash in keyHashes)
        {
            if (previous == hash)
            {
                continue;
            }

            previous = hash;
            await AcquirePreparationLockAsync(statement, LockResource.Entry(objectId, hash), LockMode.Exclusive, cascade, cancellationToken).ConfigureAwait(false);
        }
    }

    // The record and index entries end together. The replacement determines which large
    // values survive and which parent keys a deferred check needs to revisit.
    private ValueTask RemoveVersionAsync(SqlStatementContext statement, StorageTransaction bracket, SqlCatalogTable table,
        SqlRowId row, object?[] values, CancellationToken cancellationToken,
        (byte[] Record, object?[] Values)? replacement = null, List<SqlLiveIndex>? indexes = null)
    {
        statement.Metrics.RecordRowRead();
        if (table.ClusteredIndex is not null)
        {
            statement.Metrics.Spill?.Kept?.Forget();
            return RemoveClusteredAsync(statement, bracket, table, row, values, indexes ?? GetLiveIndexes(table, statement),
                replacement, cancellationToken);
        }
        SqlRowVersions.End(_storage, table, row, bracket, statement.Transaction.Sequence,
            statement.Coordinator.VersionStore, replacement?.Record);
        statement.Metrics.Spill?.Kept?.Forget();
        return TombstoneIndexEntriesAsync(statement, indexes ?? GetLiveIndexes(table, statement), table, values,
            row, cancellationToken, replacement?.Values);
    }

    // Keep both sides of a replacement together. An upsert must remember the new row
    // before its first index entry, even when a later entry fails.
    private ValueTask<SqlRowId> AddVersionAsync(SqlStatementContext statement, StorageTransaction bracket, SqlCatalogTable table,
        byte[] record, object?[] values, CancellationToken cancellationToken,
        (SqlRowId Row, object?[] Values)? previous = null, List<SqlLiveIndex>? indexes = null,
        SqlInsertBatch? writtenRows = null, bool checkCancellation = true)
    {
        statement.Metrics.Spill?.Kept?.Forget();
        if (checkCancellation) { cancellationToken.ThrowIfCancellationRequested(); }
        ReadOnlyMemory<byte> payload = default;
        var row = table.ClusteredIndex is null
            ? SqlRowVersions.Insert(_storage, table, bracket, record, statement.Coordinator.VersionStore, previous?.Row)
            : SqlRowVersions.PrepareClustered(_storage, table, bracket, record, statement, out payload);
        writtenRows?.AddWrittenRow(row, table.ClusteredIndex is not null);
        indexes ??= GetLiveIndexes(table, statement);
        if (table.HasDeferrableForeignKeys)
        {
            RecordDeferredReferences(statement, table, values, row, cancellationToken);
        }
        return table.ClusteredIndex is null
            ? InsertEntriesAsync(statement, bracket, indexes, table, values, row, cancellationToken)
            : AddClusteredAsync(statement, bracket, indexes, table, values, row, cancellationToken, record, payload, previous?.Values);
    }

    private async ValueTask<SqlRowId> InsertEntriesAsync(
        SqlStatementContext statement,
        StorageTransaction bracket,
        List<SqlLiveIndex> indexes,
        SqlCatalogTable table,
        object?[] values,
        SqlRowId row,
        CancellationToken cancellationToken)
    {
        foreach (var liveIndex in indexes)
        {
            if (liveIndex.Handle is PostingIndex posting)
            {
                await ChangePostingsAsync(table, statement, liveIndex, posting, values, row, insert: true, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (!MatchesIndex(table, liveIndex.Metadata, values, prepared: true)) { continue; }
            var key = BuildIndexKey(table, liveIndex.KeyOrdinals, values, liveIndex.Metadata.KeyOrders);
            var payload = BuildIndexPayload(table, liveIndex.Metadata, values, key.Length);
            try
            {
                // SQL NULL keys are distinct within a partial unique index. The
                // existing version insertion API preserves stamps and bypasses physical
                // equality rejection; the same logical undo ledger still owns the entry.
                if (PartialNullKey(liveIndex.Metadata, liveIndex.KeyOrdinals, values))
                {
                    await liveIndex.Index.InsertVersionAsync(bracket, key, row.Number, statement.Transaction.Sequence,
                        TransactionSequence.None, payload, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await liveIndex.Index.InsertAsync(statement.Transaction, key, row.Number,
                        payload, statement.HeldSnapshot, cancellationToken).ConfigureAwait(false);
                }
            }
            // The key is free, but the transaction still reads the row that held it: first-updater-wins, as for an
            // update of that row.
            catch (IndexUniqueViolationException conflict) when (conflict.Deleter != TransactionSequence.None)
            {
                throw new TransactionAbortedException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    _errorExecutorEnsureLatestVersionFailure, table.Schema, table.Name, conflict.Deleter));
            }
            catch (IndexUniqueViolationException)
            {
                throw new SqlConstraintViolationException(liveIndex.Metadata.Name, $"{table.Schema}.{table.Name}", "UNIQUE",
                    SafeValue(liveIndex.KeyOrdinals.MapToArray(ordinal => values[ordinal])));
            }
            statement.Coordinator.VersionStore.RecordIndexEntryCreated(statement.Transaction.Sequence, liveIndex.Versions, key.Encoded, row.Number);
        }
        return row;
    }

    /// <summary>
    /// Tombstones one row version's entries in every index with the writing
    /// transaction's sequence (mirroring the row version's deleter stamp), and
    /// records them in the ledger so a logical rollback restores them.
    /// </summary>
    private async ValueTask TombstoneIndexEntriesAsync(
        SqlStatementContext statement,
        List<SqlLiveIndex> indexes,
        SqlCatalogTable table,
        object?[] values,
        SqlRowId row,
        CancellationToken cancellationToken,
        object?[]? replacement = null)
    {
        if (_catalog.HasIncomingDeferrableReferences(table))
        {
            RecordDeferredParentRemoval(statement, table, values, replacement, row, cancellationToken);
        }
        foreach (var liveIndex in indexes)
        {
            if (liveIndex.Handle is PostingIndex posting)
            {
                await ChangePostingsAsync(table, statement, liveIndex, posting, values, row, insert: false, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (!MatchesIndex(table, liveIndex.Metadata, values, prepared: true)) { continue; }
            var key = BuildIndexKeyUnchecked(table, liveIndex.KeyOrdinals, values, liveIndex.Metadata.KeyOrders);
            if (PartialNullKey(liveIndex.Metadata, liveIndex.KeyOrdinals, values))
            {
                // Attach a borrowed handle to the same fixed root and shared tree latch,
                // with no key-lock manager. Only NULL-containing partial keys use it.
                // DeleteAsync still stamps the exact existing version atomically: no
                // erase/reinsert gap is visible to an older cursor or snapshot.
                var index = NullKeyDeleteIndex(liveIndex.Index, statement.Coordinator, table.ObjectId, liveIndex.Metadata.Name);
                await index.DeleteAsync(statement.Transaction, key, row.Number, cancellationToken).ConfigureAwait(false);
            }
            else { await liveIndex.Index.DeleteAsync(statement.Transaction, key, row.Number, cancellationToken).ConfigureAwait(false); }
            statement.Coordinator.VersionStore.RecordIndexEntryTombstoned(statement.Transaction.Sequence, liveIndex.Versions, key.Encoded, row.Number);
        }
    }

    private BTreeIndex NullKeyDeleteIndex(BTreeIndex canonical, TransactionCoordinator coordinator, ulong objectId, string name)
        => _nullKeyDeleteIndexes.TryGetValue(canonical, out var found) ? found
            : CacheNullKeyDeleteIndex(canonical, coordinator, objectId, name);

    // Keep both closure factories off the ordinary tombstone path and the cache-hit path.
    private BTreeIndex CacheNullKeyDeleteIndex(BTreeIndex canonical, TransactionCoordinator coordinator, ulong objectId, string name)
        => _nullKeyDeleteIndexes.GetValue(canonical, _ => AttachNullKeyDeleteIndex(coordinator, objectId, name));

    private BTreeIndex AttachNullKeyDeleteIndex(TransactionCoordinator coordinator, ulong objectId, string name)
    {
        var registration = _indexManager.Registration(objectId, name);
        var manager = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = _storage,
            ExistingIndexes = [registration with { ObjectId = _indexManager.PageOwner(registration) }],
            TransactionSource = context => SqlDatabase.ResolveStatementBracket(coordinator, context),
            PruneQueue = _indexManager.PruneQueue,
        });
        manager.TryGetIndex(_indexManager.PageOwner(registration), name, out var index);
        return index!;
    }

    /// <summary>
    /// Translates the index layer's unique violation into the area's error
    /// surface at the model boundary (the recorded child-root error policy).
    /// The statement's physical bracket has already rolled back — the session
    /// stays usable.
    /// </summary>
    private static DatabaseException TranslateUniqueViolation(SqlCatalogTable table, IndexUniqueViolationException exception)
        => new SqlConstraintViolationException(exception.IndexName, $"{table.Schema}.{table.Name}", "UNIQUE");

    /// <summary>
    /// The latest-state check under the exclusive row lock: a target tombstoned
    /// by a concurrently committed transaction is a write-write conflict,
    /// first-updater-wins, and ends this try of the statement. (A snapshot
    /// visibility check alone would admit write skew; this is the B+Tree
    /// uniqueness-discipline precedent applied to row updates.)
    /// </summary>
    /// <exception cref="TransactionAbortedException">The row was modified by a concurrently committed transaction.</exception>
    /// <exception cref="StorageCorruptionException">
    /// The stored record is too short for its stamps (#1362).
    /// </exception>
    private void EnsureLatestVersion(SqlCatalogTable table, SqlRowId rowId, TransactionSequence self, bool codeSerialization = false,
        LockMode mode = LockMode.Exclusive)
    {
        var (_, deleter) = ReadVersionStamps(table, rowId);

        if (deleter != TransactionSequence.None && deleter != self)
        {
            throw VersionConflict(table, rowId, deleter, codeSerialization, mode);
        }
    }

    /// <summary>
    /// Reads the writer and deleter stamps of a retained row version under its row lock.
    /// </summary>
    /// <exception cref="StorageCorruptionException">
    /// The stored record is too short for its stamps (#1362).
    /// </exception>
    private (TransactionSequence Writer, TransactionSequence Deleter) ReadVersionStamps(SqlCatalogTable table, SqlRowId row)
    {
        _metrics?.RecordRowRead();
        return SqlRowVersions.ReadStamps(_storage, table, row);
    }

    // ── DDL ────────────────────────────────────────────────────────────

    /// <summary>
    /// Awaits one catalog self-commit of a DDL statement that changes what a reopened database
    /// shows (it publishes, alters or removes a definition) and records it on the statement once
    /// its commit returned. The session reads the record when the statement meets an offline
    /// storage: a statement that already committed such a change is unconfirmed, because the
    /// change survives the reopen; one that committed none is refused like any other statement
    /// (#1272). A commit whose own record was written before its flush failed is unconfirmed
    /// either way (<c>StorageOfflineException.CommitRecordWritten</c>).
    /// </summary>
    /// <remarks>
    /// A durable step nothing can reach before the catalog publishes it is not recorded: CREATE
    /// TABLE's identity reservation persists only the object-id counter, and the index trees CREATE
    /// TABLE, ADD CONSTRAINT and CREATE INDEX build before their catalog commit are orphaned pages
    /// until it. A statement that failed after them leaves a reopened database without the table or
    /// index, so it is refused, and a retry is safe.
    /// </remarks>
    /// <param name="statement">The DDL statement.</param>
    /// <param name="commit">The self-commit.</param>
    /// <returns>A task that completes once the bracket committed.</returns>
    private static async ValueTask SelfCommitAsync(SqlStatementContext statement, ValueTask commit)
    {
        await commit.ConfigureAwait(false);
        statement.Metrics.RecordSelfCommit();
        AfterSelfCommit?.Invoke();
    }

    /// <summary>
    /// Awaits one catalog self-commit of a DDL statement that changes what a reopened database shows
    /// and records it on the statement once its commit returned (see
    /// <see cref="SelfCommitAsync(SqlStatementContext, ValueTask)"/>).
    /// </summary>
    /// <typeparam name="T">The commit's result.</typeparam>
    /// <param name="statement">The DDL statement.</param>
    /// <param name="commit">The self-commit.</param>
    /// <returns>The commit's result.</returns>
    private static async ValueTask<T> SelfCommitAsync<T>(SqlStatementContext statement, ValueTask<T> commit)
    {
        T result = await commit.ConfigureAwait(false);
        statement.Metrics.RecordSelfCommit();
        AfterSelfCommit?.Invoke();
        return result;
    }

    private async Task<DatabaseResult> ExecuteCreateTableAsync(SqlCreateTablePlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        SqlNamespaces.Require(_catalog, plan.Schema);
        if (plan.IfNotExists && _catalog.TryGetTable(plan.Schema, plan.Name, out _))
        {
            // A schema statement must not adopt an object created after planning.
            // Ordinary ad-hoc IF NOT EXISTS still returns a no-op.
            if (statement.ProvisioningSchema is not null)
            {
                throw new SqlExecutionException(SqlExecutionException.DuplicateTableCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.TableProvisioningCollision, plan.Schema, plan.Name));
            }

            return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
        }

        await CreateConstrainedTableAsync(plan, statement, cancellationToken).ConfigureAwait(false);
        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    /// <summary>
    /// Drops a column as a catalog-only change (#1241): the catalog marks the column's
    /// physical ordinal dropped in one self-committed record and no stored version is
    /// read or written. Every version keeps the dropped component, which every decode
    /// skips (<see cref="SqlRowCodec.Decode"/>), and versions written afterwards store
    /// NULL there, or nothing when no live column follows. This is PostgreSQL's DROP COLUMN: <c>ATExecDropColumn</c>
    /// (<c>src/backend/commands/tablecmds.c:9355</c>) reaches <c>RemoveAttributeById</c>,
    /// which sets <c>attisdropped</c> and rewrites no tuple
    /// (<c>src/backend/catalog/heap.c:1692-1732</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The statement takes the table's Exclusive lock, so in-flight row writers finish
    /// first. A writer waiting with the old definition replans after the grant. The
    /// constraint checks read a stable definition. The statement takes the gate only
    /// for the catalog bracket and scans no rows, so the work is O(1) in the table's size.
    /// </para>
    /// <para>
    /// The one durable step is the catalog commit. A crash before it leaves the old
    /// definition, one after it the new one, and every stored version decodes correctly
    /// under either, because no physical ordinal is reused. For the same reason a SELECT
    /// that takes no table lock and overlaps the drop reads every value in its own
    /// column whichever definition it bound. One bound before the drop still sees the
    /// dropped column, with the values of the versions its snapshot sees; a version written
    /// after the drop is never visible to it, because the statement's snapshot is taken
    /// before it binds (<see cref="SqlStatementContext"/>) and every later writer waits for
    /// this statement's Exclusive lock.
    /// </para>
    /// </remarks>
    private async Task<DatabaseResult> ExecuteDropColumnAsync(SqlDropColumnPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (!_catalog.TryGetTable(plan.Schema, plan.Name, out var before))
        {
            throw new SqlExecutionException(SqlExecutionException.UndefinedTableCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.TableMissing, plan.Schema, plan.Name));
        }

        var ownedGrants = await LockOwnedSequencesAsync([before], statement, cancellationToken).ConfigureAwait(false);
        await statement.Coordinator.LockManager.AcquireAsync(
            statement.DdlLockOwner, LockResource.Object(before.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);

        VerifyOwnedSequences([before], ownedGrants, statement);
        SqlCatalogTable current = ReadCurrentTable(before);
        EnsureCanChange(current.Owner, current.Name, current.OwningSchema, "ALTER TABLE DROP COLUMN", statement);
        EnsureSameIdentity(before, current);
        EnsureNoViewReads(current, plan.ColumnName);
        EnsureGenerationIndependent(current, plan.ColumnName, cancellationToken);
        EnsureCanDropColumn(current, plan.ColumnName, cancellationToken);

        // Bind the projected version before publication, while folding still belongs to the
        // caller's cancellable validation. The catalog remains authoritative for invalid drops.
        int ordinal = Enumerable.Range(0, current.Columns.Count).FirstOrDefault(
            index => current.Columns[index].Name.Equals(plan.ColumnName, StringComparison.OrdinalIgnoreCase), -1);
        SqlCatalogTable? prepared = null;
        if (ordinal >= 0 && current.Columns.Count > 1 &&
            !current.PrimaryKeyColumns.Contains(plan.ColumnName, StringComparer.OrdinalIgnoreCase))
        {
            prepared = new SqlCatalogTable(current.ObjectId, current.Schema, current.Name,
                current.Columns.Where((_, index) => index != ordinal).ToArray(), current.PrimaryKeyColumns,
                current.Owner, current.OwningSchema, current.Constraints,
                [.. current.DroppedColumnOrdinals, current.GetPhysicalOrdinal(ordinal)]);
            _definitions.Get(prepared, cancellationToken);
        }

        var droppedIndexes = _catalog.GetIndexes(current.ObjectId).Where(index => index.RetiresOnColumnDrop(plan.ColumnName)).ToArray();
        foreach (var index in droppedIndexes) { EnsureCanChange(index.Owner, index.Name, index.OwningSchema, "ALTER TABLE DROP COLUMN dependency", statement); }

        // The authoritative step: the catalog checks the drop again under its own lock
        // and commits it. Bind the published version before the statement completes, as
        // every DDL does, so no later write parses its definitions.
        var updated = await SelfCommitAsync(statement, _catalog.DropColumnAsync(
            plan.Schema, plan.Name, plan.ColumnName, cancellationToken, statement.ScriptReceipt)).ConfigureAwait(false);
        await RemoveDroppedIndexesAsync(statement, droppedIndexes, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        if (prepared is not null) { _definitions.Adopt(updated, prepared, CancellationToken.None); }
        else { _definitions.Get(updated, CancellationToken.None); }
        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    private async Task<DatabaseResult> ExecuteDropTableAsync(SqlDropTablePlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        async Task<DatabaseResult> AbsentAsync()
        {
            if (plan.IfExists)
            {
                if (statement.ScriptReceipt is { } publication)
                {
                    await SelfCommitAsync(statement, _catalog.DropTableAsync(plan.Schema, plan.Name, cancellationToken, publication)).ConfigureAwait(false);
                }
                return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
            }

            throw new SqlCatalogException(SqlExecutionException.UndefinedTableCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.TableMissing, plan.Schema, plan.Name));
        }

        if (!plan.IfExists) { SqlNamespaces.Require(_catalog, plan.Schema); }
        if (SqlNamespaces.Find(_catalog, plan.Schema) is null || !_catalog.TryGetTable(plan.Schema, plan.Name, out var table))
        {
            return await AbsentAsync().ConfigureAwait(false);
        }

        // The DDL-vs-writer interlock: an Exclusive table lock waits for every
        // in-flight row writer (IntentExclusive holders) to finish before the
        // table is dropped — and blocks new ones until this transaction ends.
        var ownedGrants = await LockOwnedSequencesAsync([table], statement, cancellationToken).ConfigureAwait(false);
        await statement.Coordinator.LockManager.AcquireAsync(
            statement.DdlLockOwner, LockResource.Object(table.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);

        VerifyOwnedSequences([table], ownedGrants, statement);
        if (!_catalog.TryGetTable(plan.Schema, plan.Name, out var current))
        {
            return await AbsentAsync().ConfigureAwait(false);
        }
        EnsureCanChange(current.Owner, current.Name, current.OwningSchema, "DROP TABLE", statement);
        EnsureSameIdentity(table, current);
        table = current;
        EnsureNoViewReads(table);
        if (IncomingReferences(table).Any(reference => reference.Child.ObjectId != table.ObjectId))
        {
            throw new SqlExecutionException(SqlExecutionException.DependentObjectsCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.TableForeignKeyDependent, table.Name));
        }

        // The table's indexes fall with it. The catalog removes their metadata
        // and registrations atomically with the table record; the live trees
        // then leave the manager's directory (their owner-tagged pages await the
        // reclamation worker). Order matters: catalog first (durable), directory
        // second, all under the exclusive lock so no writer maintains a ghost.
        var droppedIndexes = table.AllIndexes(_catalog.GetIndexes(table.ObjectId));

        await SelfCommitAsync(statement, _catalog.DropTableAsync(plan.Schema, plan.Name, cancellationToken,
            statement.ScriptReceipt, FindMainTrees([table]))).ConfigureAwait(false);

        await RemoveDroppedIndexesAsync(statement, droppedIndexes, cancellationToken: CancellationToken.None).ConfigureAwait(false);

        // The catalog committed the retired identity with the unpublication. The
        // version-purge worker reclaims its rows and trees after existing readers finish.
        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    // Catalog unpublication is irrevocable. Caller cancellation or a failed binding/directory
    // removal must not leave other retired handles live when reclamation frees their pages.
    private async Task RemoveDroppedIndexesAsync(SqlStatementContext statement,
        IReadOnlyList<SqlCatalogIndex> indexes, List<Exception>? failures = null, CancellationToken cancellationToken = default,
        bool abandonOwner = true)
    {
        foreach (var index in indexes)
        {
            try
            {
                if (index.Posting is not null || _indexManager.TryGetIndex(index.TableObjectId, index.Name, out _))
                {
                    await _indexManager.DropIndexAsync(statement.Transaction, index.TableObjectId, index.Name, cancellationToken, abandonOwner).ConfigureAwait(false);
                }
            }
            catch (Exception failure)
            {
                // Complete the remaining mandatory removals before reporting any failures.
                (failures ??= []).Add(failure);
            }
        }
        if (failures is not null) { throw new AggregateException(failures); }
    }

    /// <summary>
    /// Acquires a table-grain lock for a DDL statement by schema-qualified name.
    /// </summary>
    private async ValueTask AcquireObjectLockAsync(
        SqlStatementContext statement,
        string schema,
        string name,
        string operation,
        CancellationToken cancellationToken)
    {
        if (_catalog.TryGetTable(schema, name, out var table))
        {
            var ownedGrants = await LockOwnedSequencesAsync([table], statement, cancellationToken).ConfigureAwait(false);
            await statement.Coordinator.LockManager.AcquireAsync(
                statement.DdlLockOwner, LockResource.Object(table.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);

            VerifyOwnedSequences([table], ownedGrants, statement);
            SqlCatalogTable current = ReadCurrentTable(table);
            EnsureCanChange(current.Owner, current.Name, current.OwningSchema, operation, statement);
            EnsureSameIdentity(table, current);
            return;
        }

        throw new SqlCatalogException(SqlExecutionException.UndefinedTableCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.TableMissing, schema, name));
    }

    /// <summary>
    /// Builds a secondary index in bounded brackets under the table's Exclusive
    /// lock. The catalog commit confirms all the preceding build brackets when
    /// it publishes the description and registration together. The
    /// build walks every stored version — visible or not — and inserts entries
    /// carrying the version's original stamps, so snapshots older than the index
    /// read exactly what the equivalent row scan shows them. Uniqueness is
    /// checked across the live versions during the build (the exclusive lock
    /// excludes concurrent writers, so live state cannot move underneath it).
    /// </summary>
    private async Task<DatabaseResult> ExecuteCreateIndexAsync(SqlCreateIndexPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        bool IndexExists(SqlCatalogTable candidate)
        {
            if (plan.DropExisting) { return false; }
            if (candidate.Constraints.Any(constraint => constraint.Name.Equals(plan.IndexName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new SqlExecutionException(SqlExecutionException.DuplicateObjectCode, string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ConstraintNameExists, plan.IndexName, candidate.Name));
            }
            if (!_catalog.TryGetIndex(candidate.ObjectId, plan.IndexName, out _)) { return false; }
            if (statement.ProvisioningSchema is not null)
            {
                throw new SqlExecutionException(SqlExecutionException.DuplicateTableCode, string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.IndexProvisioningCollision, plan.IndexName, candidate.Schema, candidate.Name));
            }
            if (plan.IfNotExists) { return true; }
            throw new SqlExecutionException(SqlExecutionException.DuplicateTableCode, string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ExecutionIndexExists, plan.IndexName, candidate.Schema, candidate.Name));
        }

        var planned = plan.Table;
        if (IndexExists(planned)) { return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0); }

        await statement.Coordinator.LockManager.AcquireAsync(
            statement.DdlLockOwner, LockResource.Object(planned.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);

        var table = ReadCurrentTable(planned);
        EnsureSameIdentity(planned, table);
        if (IndexExists(table)) { return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0); }

        var old = plan.DropExisting ? RequireReplacement(table, plan, statement) : null;
        var owner = statement.ProvisioningSchema is null ? DatabaseObjectOwner.Adhoc : DatabaseObjectOwner.Schema;
        var metadata = new SqlCatalogIndex(table.ObjectId, old?.Name ?? plan.IndexName, plan.ColumnNames, plan.IsUnique,
            old?.Owner ?? owner, old is null ? statement.ProvisioningSchema : old.OwningSchema,
            isPrimaryKey: old?.IsPrimaryKey == true, predicate: plan.PartialIndex?.Predicate,
            predicateColumns: plan.PartialIndex?.PredicateColumns, predicateFunctionCalls: plan.PartialIndex?.PredicateFunctionCalls, keyOrders: plan.KeyOrders)
        {
            IsClustered = plan.IsClustered == true,
            Posting = plan.Posting,
            IncludedColumns = plan.IncludedColumns,
        };
        if (!ReferenceEquals(planned, table))
        {
            // An unrelated column change may move live ordinals. Every key, payload
            // and predicate column must still designate the same physical component.
            foreach (string name in metadata.Dependencies)
            {
                if (table.FindColumn(name) is null ||
                    planned.GetPhysicalOrdinal(FindColumnOrdinal(planned, name)) != table.GetPhysicalOrdinal(FindColumnOrdinal(table, name)))
                {
                    throw new SqlDefinitionChangedException(table);
                }
            }
        }
        var ordinals = new int[plan.ColumnNames.Count];
        for (int i = 0; i < ordinals.Length; i++)
        {
            ordinals[i] = FindColumnOrdinal(table, plan.ColumnNames[i]);
        }
        if (metadata.Predicate is not null) { _definitions.GetIndexPredicate(table, metadata, cancellationToken); }
        if (statement.ScriptReceipt is { } receipt)
        {
            SqlCatalog.CheckScriptReceipt(receipt, SqlObjectIdentity.Index(table.Schema, table.Name, metadata.Name),
                generationAdvance: 1, createsObject: old is null);
        }
        if (metadata.IsClustered || old?.IsClustered == true)
        {
            await ChangeClusteringAsync(table, table, [metadata], old,
                metadata.IsClustered ? "CREATE CLUSTERED INDEX" : "CREATE NONCLUSTERED INDEX",
                statement, cancellationToken, createIndex: true).ConfigureAwait(false);
            return new SqlQueryResult(DatabaseResultStatus.Success, 0);
        }
        if (metadata.Posting is not null && table.ClusteredIndex is not null && table.RowNumberIndex is null)
        {
            await BuildFirstPostingAsync(table, metadata, ordinals, statement, cancellationToken).ConfigureAwait(false);
            return new SqlQueryResult(DatabaseResultStatus.Success, 0);
        }
        var definition = new IndexDefinition(metadata.Name, metadata.Kind, plan.IsUnique);
        bool registered = false;
        int commitsBeforePublication = statement.Metrics.SelfCommits;

        try
        {
            // Table X precedes apply gate, index directory/tree latch and page pins.
            // X remains held through publication and all cleanup; session disposal releases it.
            await BuildIndexAsync(table, definition, ordinals, statement,
                () => registered = true, cancellationToken, metadata, replacement: old is not null).ConfigureAwait(false);
            // Metadata + registrations persist in ONE catalog self-commit: a crash
            // cannot leave a described index without a tree registration (or the
            // reverse). The abandonment intent covers a crash before this write.
            var registration = _indexManager.Registration(table.ObjectId, metadata.Name, replacement: old is not null);
            var retiring = LastPostingTree(table, old);
            IndexBuildBoundary?.Invoke("publication-before", 0, _storage.JournalLength);
            await SelfCommitAsync(statement, _catalog.CreateIndexAsync(
                metadata, [registration], cancellationToken, statement.ScriptReceipt, old,
                old is null ? null : () => _indexManager.Exchange(table.ObjectId, metadata.Name),
                retireNumbers: retiring)).ConfigureAwait(false);
            if (retiring is not null)
            {
                await RemoveDroppedIndexesAsync(statement, [table.RowNumberIndex!]).ConfigureAwait(false);
            }
            if (old is not null) { RewriteStage?.Invoke("Published", 0); }
            IndexBuildBoundary?.Invoke("publication-after", 0, _storage.JournalLength);
        }
        catch
        {
            // A canceled build or publication must leave no unpublished directory entry.
            // Once publication committed, its enforcing tree must remain registered.
            if (registered && statement.Metrics.SelfCommits == commitsBeforePublication)
            {
                await _indexManager.DropIndexAsync(statement.Transaction, table.ObjectId, metadata.Name, CancellationToken.None, replacement: old is not null).ConfigureAwait(false);
            }

            throw;
        }

        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    /// <summary>
    /// Drops a secondary index under the table's Exclusive lock: the catalog
    /// removes the metadata and registration first (one durable self-commit —
    /// the authoritative drop), then the live tree leaves the manager's
    /// directory. The reclamation worker frees its pages. The pruning queue
    /// skips a retiring owner even before the live directory detaches it.
    /// </summary>
    private async Task<DatabaseResult> ExecuteDropIndexAsync(SqlDropIndexPlan plan, SqlStatementContext statement, CancellationToken cancellationToken,
        string operation = "DROP INDEX")
    {
        if (!_catalog.TryGetIndex(plan.Table.ObjectId, plan.IndexName, out var metadata))
        {
            // The live catalog lists no index of a table that was replaced after the plan.
            EnsureSameIdentity(plan.Table, ReadCurrentTable(plan.Table));
            if (plan.IfExists)
            {
                if (statement.ScriptReceipt is { } publication)
                {
                    await SelfCommitAsync(statement, _catalog.DropIndexAsync(plan.Table.ObjectId, plan.IndexName, [], cancellationToken, publication)).ConfigureAwait(false);
                }
                return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
            }

            throw new SqlExecutionException(SqlExecutionException.UndefinedObjectCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecutionIndexMissing, plan.IndexName, plan.Table.Schema, plan.Table.Name));
        }

        await statement.Coordinator.LockManager.AcquireAsync(
            statement.DdlLockOwner, LockResource.Object(plan.Table.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);

        SqlCatalogTable currentTable = ReadCurrentTable(plan.Table);
        if (!_catalog.TryGetIndex(currentTable.ObjectId, plan.IndexName, out metadata))
        {
            EnsureSameIdentity(plan.Table, currentTable);
            if (plan.IfExists)
            {
                if (statement.ScriptReceipt is { } publication)
                {
                    await SelfCommitAsync(statement, _catalog.DropIndexAsync(plan.Table.ObjectId, plan.IndexName, [], cancellationToken, publication)).ConfigureAwait(false);
                }
                return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
            }

            throw new SqlExecutionException(SqlExecutionException.UndefinedObjectCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecutionIndexMissing, plan.IndexName, currentTable.Schema, currentTable.Name));
        }

        EnsureCanChange(metadata.Owner, metadata.Name, metadata.OwningSchema, "DROP INDEX", statement);
        EnsureCanDropIndex(currentTable, metadata);
        EnsureSameIdentity(plan.Table, currentTable);

        if (metadata.IsClustered)
        {
            await ChangeClusteringAsync(currentTable, currentTable, null, metadata, operation,
                statement, cancellationToken).ConfigureAwait(false);
            return new SqlQueryResult(DatabaseResultStatus.Success, 0);
        }

        // DROP uses the current catalog slot under _writer.
        var retiring = LastPostingTree(currentTable, metadata);
        if (retiring is not null) { IndexBuildBoundary?.Invoke("drop-before", 0, _storage.JournalLength); }
        await SelfCommitAsync(statement, _catalog.DropIndexAsync(plan.Table.ObjectId, metadata.Name, [],
            cancellationToken, statement.ScriptReceipt, sessionDrop: true, retireNumbers: retiring)).ConfigureAwait(false);

        await RemoveDroppedIndexesAsync(statement, retiring is null ? [metadata] : [metadata, currentTable.RowNumberIndex!],
            cancellationToken: CancellationToken.None).ConfigureAwait(false);
        if (retiring is not null) { IndexBuildBoundary?.Invoke("drop-after", 0, _storage.JournalLength); }

        return new SqlQueryResult(DatabaseResultStatus.Success, affectedCount: 0);
    }

    private static void EnsureCanChange(
        DatabaseObjectOwner owner,
        string objectName,
        string? owningSchema,
        string operation,
        SqlStatementContext statement)
    {
        if (owner == DatabaseObjectOwner.Schema &&
            !string.Equals(statement.ProvisioningSchema, owningSchema, StringComparison.OrdinalIgnoreCase))
        {
            throw new DatabaseObjectLockedException(objectName, owningSchema!, operation, new Diagnostic { Code = SqlExecutionException.InsufficientPrivilegeCode });
        }
    }

    private SqlCatalogTable ReadCurrentTable(SqlCatalogTable expected)
    {
        if (!_catalog.TryGetTable(expected.Schema, expected.Name, out SqlCatalogTable current))
        {
            throw new SqlDefinitionChangedException(expected);
        }

        return current;
    }

    private static void EnsureSameIdentity(SqlCatalogTable expected, SqlCatalogTable current)
    {
        // An object lock protects a catalog identity, not a reusable name. A
        // drop/recreate during the wait must never authorize changes to the new object.
        if (expected.ObjectId != current.ObjectId)
        {
            throw new SqlDefinitionChangedException(expected);
        }
    }

    // ── Scan / seek + coercion helpers ─────────────────────────────────

    /// <summary>
    /// Enumerates a statement's candidate rows through its access path: an index
    /// seek reads the B+Tree with the statement snapshot; everything else
    /// is the per-object scan. A seek whose index is not attached (torn-state
    /// defense) falls back to the scan — the residual predicate makes the
    /// fallback invisible except in cost.
    /// </summary>
    private IEnumerable<(SqlRowId Row, object?[] Values)> EnumerateRows(
        SqlRelationSource source,
        SqlAccessPath access,
        SqlStatementContext statement,
        CancellationToken cancellationToken)
        => EnumerateRows(source, access, _subqueryValues, statement, cancellationToken);

    // A recursive input passes the frame it reads for, which is not the current one there.
    private IEnumerable<(SqlRowId Row, object?[] Values)> EnumerateRows(
        SqlRelationSource source,
        SqlAccessPath access,
        SqlSubqueryValues? frame,
        SqlStatementContext statement,
        CancellationToken cancellationToken, bool target = false)
    {
        var table = source.Table!;
        if (access is SqlEmptyPath)
        {
            statement.Metrics.AccessPath = "empty";
            return [];
        }
        if (access is SqlOuterSeekPath outer)
        {
            if (ResolveOuterSeek(table, outer, frame, cancellationToken) is not { } resolved)
            {
                statement.Metrics.AccessPath = $"seek:{outer.Index.Name}";
                return [];
            }
            access = resolved;
        }
        if (access is SqlSpatialPath spatial)
        { return SpatialRows(source, spatial, statement, cancellationToken, target); }
        if (access is SqlFullTextPath text)
        { return SearchRows(source, text, statement, cancellationToken, target); }
        if (target && access is SqlCoveredIndexPath leaf) { access = leaf.Seek; }
        if (access is SqlCoveredIndexPath covered)
        {
            statement.Metrics.AccessPath = $"seek:{covered.Seek.Index.Name}";
            return ReadCoveredAccess(source, covered, statement, cancellationToken);
        }
        if (access is SqlIndexSeekPath seek && TryResolveSeekTree(table, seek.Index, out var index))
        {
            // DML's IX object lock stabilizes these lookups against DDL's X lock.
            // An ordinary single-table SELECT takes no object lock. DROP removes catalog metadata before detaching
            // the tree. A reused name must never apply old bounds to a replacement's keys.
            // The manager and catalog directory locks are taken and released separately.
            statement.Metrics.AccessPath = $"seek:{seek.Index.Name}";
            return SeekRows(source, seek, index, statement, cancellationToken, target: target);
        }

        if (access is SqlKeyedRowsPath keyed) { return ReadKeyedRows(source, keyed, false, frame, statement, cancellationToken, target); }
        statement.Metrics.AccessPath = "scan";
        return Scan(source, statement, cancellationToken, target: target);
    }

    /// <summary>Never applies a planned key shape to a detached or same-name replacement tree.</summary>
    private bool TryResolveSeekTree(SqlCatalogTable table, SqlCatalogIndex planned, out BTreeIndex index)
        => (_indexManager.TryGetIndex(table.ObjectId, planned.Name, out index!) &&
            _catalog.TryGetIndex(table.ObjectId, planned.Name, out var current) && ReferenceEquals(current, planned)) ||
            _catalog.TryGetTruncatedIndex(table, planned, out index!);

    // Specialize the readers without adding a captured flag to either iterator.
    // The JIT folds the shape test for each of these two value types.
    private readonly struct DataRow;
    private readonly struct TargetRow;

    /// <summary>
    /// Drives an index seek: incrementally reads visible entries in the seek's key
    /// range through the STATEMENT snapshot (the same snapshot the equivalent
    /// scan filters through, the equivalence anchor), or the entry of a complete unique
    /// key without a cursor when it is the only visible one, fetches each entry's row
    /// version, and re-checks the row's stamps against the same snapshot
    /// (defense in depth: entries mirror row stamps by the maintenance
    /// discipline, so a divergence is a bug this filter contains rather than
    /// surfaces).
    /// </summary>
    private IEnumerable<(SqlRowId Row, object?[] Values)> SeekRows(
        SqlRelationSource source,
        SqlIndexSeekPath seek,
        BTreeIndex index,
        SqlStatementContext statement,
        CancellationToken cancellationToken,
        TransactionSnapshot? snapshotOverride = null, int[]? indexOrdinals = null, bool target = false)
    {
        if (target) { return SeekRowsCore<TargetRow>(source, seek, index, statement, cancellationToken, snapshotOverride, indexOrdinals); }
        if (snapshotOverride is null && !ForceHeapForCoveredReads &&
            Cover(source, seek.Index, cancellationToken, out var tree) is { } layout && ReferenceEquals(index, tree))
        { return CoveredRows(source, seek, tree, layout, statement, cancellationToken); }
        return SeekRowsCore<DataRow>(source, seek, index, statement, cancellationToken, snapshotOverride, indexOrdinals);
    }

    private IEnumerable<(SqlRowId Row, object?[] Values)> SeekRowsCore<TShape>(
        SqlRelationSource source,
        SqlIndexSeekPath seek,
        BTreeIndex index,
        SqlStatementContext statement,
        CancellationToken cancellationToken,
        TransactionSnapshot? snapshotOverride, int[]? indexOrdinals)
    {
        var table = source.Table!;
        source.Reads?.Close();
        indexOrdinals ??= _definitions.Get(table, cancellationToken).GetKey(seek.Index.ColumnNames).Ordinals;
        snapshotOverride ??= statement.Snapshot;
        var defaults = _definitions.Get(table, cancellationToken).MissingValues;
        for (int i = 0; i < seek.Keys.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int position = seek is SqlOrderedIndexPath { Reverse: true } ? seek.Keys.Count - 1 - i : i;
            if (table.ClusteredIndex is null && seek.Keys.UniquePoint(seek.Index, position))
            {
                var key = seek.Keys.Ranges is { } points ? points[position].Start.Bytes! : EncodeUniqueKey(table, seek, indexOrdinals);
                if (!index.TryFindVisible(snapshotOverride, key, out ulong entry, out bool hasOthers)) { continue; }
                if (!hasOthers && TryReadSeekRow(table, source.Reads, new SqlRowId(entry), snapshotOverride, statement, defaults, typeof(TShape) == typeof(TargetRow), out var found))
                {
                    yield return found;
                    continue;
                }
                // An older snapshot can see several entries. The cursor also handles a row
                // that no longer agrees with the entry.
            }
            var range = BuildSeekRange(table, seek, indexOrdinals, position);
            var cursor = index.OpenCursor(snapshotOverride, range, seek is SqlOrderedIndexPath { Reverse: true },
                versions: typeof(TShape) == typeof(TargetRow) && seek.Index.IsClustered,
                cancellationToken: cancellationToken);
            try
            {
                // No tree latch spans residual evaluation or a row lock wait.
                while (cursor.MoveNextAsync(cancellationToken).GetAwaiter().GetResult())
                {
                    if (table.ClusteredIndex is { } main)
                    {
                        var id = new SqlRowId(cursor.CurrentEntryReference);
                        if (seek.Index.IsClustered)
                        {
                            statement.Metrics.RecordsExamined++;
                            yield return (id, DecodeClustered(table, _definitions.Get(table, cancellationToken).GetIndex(main),
                                id, cursor.CurrentKey.Encoded.Span, cursor.CurrentPayload.Span, source.Reads, cancellationToken,
                                typeof(TShape) == typeof(TargetRow) ? cursor.CurrentVersion.Writer : null));
                        }
                        else if (FetchClustered(table, source.Reads, id, SqlRowVersions.ReadClusteringKey(cursor.CurrentPayload.Span),
                            snapshotOverride, statement, ReferenceEquals(snapshotOverride, statement.Snapshot), cancellationToken,
                            typeof(TShape) == typeof(TargetRow)) is { } fetched)
                        { yield return fetched; }
                        continue;
                    }
                    if (TryReadSeekRow(table, source.Reads, new SqlRowId(cursor.CurrentEntryReference), snapshotOverride, statement, defaults, typeof(TShape) == typeof(TargetRow), out var row))
                    { yield return row; }
                }
            }
            finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
        }
    }

    private byte[] EncodeUniqueKey(SqlCatalogTable table, SqlIndexSeekPath seek, int[] indexOrdinals)
        => SqlIndexKeyEncoding.EncodeKey(new DatabaseKeyWriter(), table, seek.Index.KeyOrders, indexOrdinals, seek.Keys.Point!, null,
            _catalog.DefaultCollation);

    // Only a row reclaimed beneath the entry is skipped; a page that fails its checksum or cannot
    // be read (#1342), or a row that does not decode (#1362), fails the statement.
    private bool TryReadSeekRow(SqlCatalogTable table, SqlReadColumns? reads, SqlRowId rowId, TransactionSnapshot snapshot, SqlStatementContext statement,
        IReadOnlyList<SqlBoundExpression?> defaults, bool target, out (SqlRowId Row, object?[] Values) row)
    {
        statement.Metrics.RecordsExamined++;
        statement.Metrics.RecordIndexEntry(reads);
        statement.Metrics.RecordBaseFetch(reads);
        if (!SqlRowVersions.TryRead(_storage, table, rowId, out var record) || !MustDecode(record.Span, table, snapshot))
        {
            row = default;
            return false;
        }

        row = (rowId, DecodeRow(record, rowId, table, defaults, out _, out _, target, reads));
        return true;
    }

    private IndexKeyRange BuildSeekRange(SqlCatalogTable table, SqlIndexSeekPath seek, int[] indexOrdinals, int position = 0)
        => SqlIndexKeyEncoding.BuildSeekRange(table, seek, indexOrdinals, _catalog.DefaultCollation, position);

    /// <summary>
    /// Scans the table's visible row versions through the statement's snapshot:
    /// a version is visible when its writer is admitted and its deleter (when
    /// stamped) is not — a visible tombstone reads as absence. Exactly one
    /// version of a logical row is visible per snapshot by construction: an
    /// update stamps the old version's deleter with the same sequence that wrote
    /// the new version. A scan runs once per outer row under a nested loop, so it opens
    /// the cursor directly. Going through <see cref="ScanVersions"/> would add an
    /// iterator to each.
    /// </summary>
    private IEnumerable<(SqlRowId Row, object?[] Values)> Scan(
        SqlRelationSource source,
        SqlStatementContext statement,
        CancellationToken cancellationToken,
        TransactionSnapshot? snapshotOverride = null, bool target = false)
    {
        if (target && source.Table?.ClusteredIndex is { } clustered)
        {
            return SeekRowsCore<TargetRow>(source, new SqlIndexSeekPath(clustered, SqlKeySet.All), MainTree(source.Table, clustered),
                statement, cancellationToken, snapshotOverride, source.Table.ShownClusteringOrdinals);
        }
        if (target) { return ScanCore<TargetRow>(source, statement, cancellationToken, snapshotOverride); }
        if (snapshotOverride is null && FindCoveredAccess(source, null, cancellationToken) is { } leaf)
        { return ReadCoveredAccess(source, leaf, statement, cancellationToken); }
        if (source.Table?.ClusteredIndex is { } main)
        {
            return SeekRowsCore<DataRow>(source, new SqlIndexSeekPath(main, SqlKeySet.All), MainTree(source.Table, main),
                statement, cancellationToken, snapshotOverride, source.Table.ShownClusteringOrdinals);
        }
        return ScanCore<DataRow>(source, statement, cancellationToken, snapshotOverride);
    }

    private IEnumerable<(SqlRowId Row, object?[] Values)> ScanCore<TShape>(
        SqlRelationSource source,
        SqlStatementContext statement,
        CancellationToken cancellationToken,
        TransactionSnapshot? snapshotOverride)
    {
        var table = source.Table!;
        source.Reads?.Close();
        var defaults = _definitions.Get(table, cancellationToken).MissingValues;
        var snapshot = snapshotOverride ?? statement.Snapshot;
        using var iterator = OpenVisibleVersions(table, snapshot, statement.Metrics, cancellationToken);

        while (iterator.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var unit = iterator.Current;
            statement.Metrics.RecordBaseFetch(source.Reads);
            var values = DecodeRow(unit.Data, unit.Row, table, defaults, out _, out _, typeof(TShape) == typeof(TargetRow), source.Reads);
            statement.Metrics.RecordsExamined++;

            yield return (unit.Row, values);
        }
    }

    /// <summary>
    /// Scans the versions of the table's rows that <paramref name="snapshot"/> sees, or
    /// every stored version without one, with its stamps, decoded through
    /// <paramref name="table"/>. Index builds pass no snapshot: an index must carry an
    /// entry for every version an older snapshot can still read, with the version's own
    /// stamps. The scan is scoped to the table's record chain (per-object pages), so its
    /// cost is O(table), not O(database). Every record the scan meets is the table's: one
    /// whose object-id prefix names another object, or that does not decode, fails the scan
    /// with <see cref="StorageCorruptionException"/> rather than being skipped (#1362). A
    /// version the snapshot hides is told by that prefix and its stamps, and its values are
    /// not decoded (<see cref="OpenVisibleVersions"/>).
    /// </summary>
    private IEnumerable<(SqlRowId Row, object?[] Values, TransactionSequence Writer, TransactionSequence Deleter, uint Step)> ScanVersions(
        SqlCatalogTable table,
        CancellationToken cancellationToken,
        SqlStatementMetrics? metrics = null,
        TransactionSnapshot? snapshot = null)
    {
        if (table.ClusteredIndex is { } main)
        {
            var tree = MainTree(table, main);
            var layout = _definitions.Get(table, cancellationToken).GetIndex(main);
            var cursor = snapshot is null ? tree.OpenVersionCursor(IndexKeyRange.All, cancellationToken: cancellationToken)
                : tree.OpenCursor(snapshot, IndexKeyRange.All, versions: true, cancellationToken: cancellationToken);
            try
            {
                while (cursor.MoveNextAsync(cancellationToken).GetAwaiter().GetResult())
                {
                    var id = new SqlRowId(cursor.CurrentEntryReference);
                    var version = cursor.CurrentVersion;
                    var cells = DecodeClustered(table, layout, id, cursor.CurrentKey.Encoded.Span,
                        cursor.CurrentPayload.Span, null, cancellationToken);
                    if (metrics is not null) { metrics.RecordsExamined++; }
                    // A visible cursor supplies the writer and step. Only a stored-version
                    // cursor exposes the deleter needed for a historical index build.
                    yield return (id, cells, version.Writer,
                        snapshot is null ? cursor.CurrentDeleter : TransactionSequence.None, version.Step);
                }
            }
            finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
            yield break;
        }
        var defaults = _definitions.Get(table, cancellationToken).MissingValues;
        using var iterator = snapshot is null
            ? SqlRowVersions.Scan(_storage, table)
            : OpenVisibleVersions(table, snapshot, metrics, cancellationToken);

        while (iterator.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var unit = iterator.Current;
            metrics?.RecordBaseFetch();
            var values = DecodeRow(unit.Data, unit.Row, table, defaults, out var writer, out var deleter);

            if (metrics is not null)
            {
                metrics.RecordsExamined++;
            }

            yield return (unit.Row, values, writer, deleter, 0);
        }
    }

    /// <summary>
    /// Coerces an evaluated value to a column's storage type, enforcing nullability and declared bounds.
    /// </summary>
    internal static object? CoerceForColumn(object? value, SqlCatalogColumn column, bool explicitCast = false)
    {
        if (value is null)
        {
            if (!column.IsNullable)
            {
                throw SqlEvaluationException.NotNullViolation(column.Name);
            }

            return null;
        }

        value = SqlLargeValue.Read(value)!;
        try
        {
            if (value is SqlCharacter character)
            {
                value = column.Type.Type == DatabaseType.Character ? character.Value : character.Text;
            }
            if (column.Enum is { } definition) { return definition.Convert(value); }
            if (value is SqlEnumValue && column.Type.Type is not (DatabaseType.String or DatabaseType.Character))
            {
                throw SqlEnumOperations.Mismatch();
            }
            if (SqlSpatialModifier.IsSpatial(column.Type.Type))
            {
                return SqlSpatial.Input(value, column.Type.Type, column.Spatial, column.Name);
            }
            if (column.Type.Type == DatabaseType.Array) { return SqlArray.ConvertTo(value, column.Type, explicitCast); }
            if (value is SqlArray) { throw SqlArray.Invalid(); }
            object converted = column.Type.Type switch
            {
                DatabaseType.Boolean => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
                DatabaseType.Int8 => Convert.ToSByte(value, CultureInfo.InvariantCulture),
                DatabaseType.Int16 => Convert.ToInt16(value, CultureInfo.InvariantCulture),
                DatabaseType.Int32 => Convert.ToInt32(value, CultureInfo.InvariantCulture),
                DatabaseType.Int64 => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                DatabaseType.Float32 => value is string realText ? SqlStandardCasts.ParseReal(realText) : Convert.ToSingle(value, CultureInfo.InvariantCulture),
                DatabaseType.Float64 => value is string floatText ? SqlStandardCasts.ParseFloat(floatText) : Convert.ToDouble(value, CultureInfo.InvariantCulture),
                DatabaseType.Decimal => value switch
                {
                    string text => SqlCastConverter.ParseNumericText(text, column.Type),
                    float or double => SqlCastConverter.ParseApproximate(value, column.Type, explicitCast),
                    _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                },
                DatabaseType.String or DatabaseType.Character or DatabaseType.Json => value as string
                    ?? Convert.ToString(value, CultureInfo.InvariantCulture)!,
                DatabaseType.JsonBinary when value is string or byte[] or SqlJsonbValue => value,
                DatabaseType.Binary when value is SqlJsonbValue => value,
                DatabaseType.Binary or DatabaseType.JsonBinary => value is byte[] bytes
                    ? bytes
                    : throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ColumnBinaryRequired, column.Name)),
                DatabaseType.Date => value switch
                {
                    DateOnly date => date,
                    string text => SqlTemporalText.ParseAssignmentDate(text),
                    DateTime dateTime => DateOnly.FromDateTime(dateTime),
                    DateTimeOffset instant => DateOnly.FromDateTime(instant.UtcDateTime),
                    _ => throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DateConversionUnsupported, value.GetType().Name)),
                },
                DatabaseType.Time => value switch
                {
                    TimeOnly time => time,
                    DateTimeOffset instant => TimeOnly.FromDateTime(instant.UtcDateTime),
                    string text => SqlTemporalText.ParseTime(text),
                    _ => throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.TimeConversionUnsupported, value.GetType().Name)),
                },
                DatabaseType.DateTime => value switch
                {
                    DateTime dateTime => DateTime.SpecifyKind(dateTime, DateTimeKind.Unspecified),
                    DateTimeOffset instant => DateTime.SpecifyKind(instant.UtcDateTime, DateTimeKind.Unspecified),
                    string text => SqlTemporalText.ParseAssignmentTimestamp(text),
                    _ => throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.TimestampConversionUnsupported, value.GetType().Name)),
                },
                DatabaseType.DateTimeOffset => value switch
                {
                    DateTimeOffset dateTimeOffset => dateTimeOffset,
                    DateTime timestamp => new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Unspecified), TimeSpan.Zero),
                    string text => SqlTemporalText.ParseAssignmentTimestampTz(text),
                    _ => throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.TimestampTzConversionUnsupported, value.GetType().Name)),
                },
                DatabaseType.TimeSpan => value switch
                {
                    TimeSpan timeSpan => timeSpan,
                    string text => SqlTemporalText.ParseInterval(text),
                    _ => throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.IntervalConversionUnsupported, value.GetType().Name)),
                },
                DatabaseType.Guid => value switch
                {
                    Guid guid => guid,
                    string text => Guid.Parse(text),
                    _ => throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.UuidConversionUnsupported, value.GetType().Name)),
                },
                _ => throw new SqlExecutionException(SqlExecutionException.UnsupportedCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ColumnStorageUnsupported, column.Type.Type)),
            };
            return SqlCastConverter.ApplyModifiers(converted, column.Type, explicitCast);
        }
        catch (SqlEvaluationException exception)
        {
            throw exception.WithContext($"Column '{column.Name}'{(column.DomainName is null ? string.Empty : $" (domain '{column.DomainName}')")}");
        }
        catch (SqlExecutionException exception)
        {
            throw exception.WithContext(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ColumnConversionFailed, value, column.Name, column.Type.Type));
        }
        catch (Exception exception) when (value is string
            && column.Type.Type is DatabaseType.Float32 or DatabaseType.Float64
            && exception is FormatException or OverflowException or InvalidCastException)
        {
            throw SqlEvaluationException.CastValueFailed(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ColumnTextConversionFailed, column.Name, column.Type.Type, exception.Message), exception);
        }
        catch (OverflowException exception) when (column.Type.Type is DatabaseType.Int8 or DatabaseType.Int16
            or DatabaseType.Int32 or DatabaseType.Int64 or DatabaseType.Float32 or DatabaseType.Float64 or DatabaseType.Decimal)
        {
            // ISO store assignment: a value the numeric column cannot hold is a numeric
            // value out of range (SQLSTATE 22003), the same fault as an overflowing result.
            throw SqlEvaluationException.NumericValueOutOfRange(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecutorCoerceForColumnSqlEvaluation, Convert.ToString(value, CultureInfo.InvariantCulture), column.Name, column.Type.Type), exception);
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or InvalidCastException or ArgumentOutOfRangeException)
        {
            throw new SqlExecutionException(SqlExecutionException.ConversionCode(exception),
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ColumnConversionFailed, value, column.Name, column.Type.Type), exception);
        }
    }

    /// <summary>
    /// Converts a comparand to the storage type of the column whose index a seek would read. A
    /// comparison takes a REAL or DOUBLE by its exact value, so a NUMERIC column gets that value here
    /// and not the printed digits an assignment stores. The planner seeks only where the converted
    /// value still equals the comparand.
    /// </summary>
    internal static object? CoerceComparand(object? value, SqlCatalogColumn column)
    {
        if (value is float or double && column.Type.Type == DatabaseType.Decimal)
        {
            try
            {
                value = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            }
            catch (OverflowException)
            {
                // No NUMERIC holds the value. The conversion below refuses it with its code.
            }
        }

        return CoerceForColumn(value, column);
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor value)
        {
            _ = value;
        }
    }
}
