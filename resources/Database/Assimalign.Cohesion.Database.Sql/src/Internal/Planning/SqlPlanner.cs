using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The binder: resolves a parsed statement against the catalog, validates
/// it against the executor's supported surface, and produces a <see cref="SqlPlan"/>.
/// Unsupported dialect features fail here with precise messages rather than
/// misexecuting.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlPlanner")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanner.DebugView))]
internal sealed partial class SqlPlanner
{
    /// <summary>
    /// The schema used when a table reference has none.
    /// </summary>
    internal const string DefaultSchema = SqlNamespaces.DefaultName;

    /// <summary>The dialect's name for a row of an INSERT's table value constructor, in diagnostics.</summary>
    private const string insertValuesClause = "INSERT ... VALUES";

    private readonly SqlCatalog _catalog;

    private readonly SqlStatementMetrics? _statementMetrics;
    private readonly IReadOnlyDictionary<string, object?>? _parameters;
    private readonly CancellationToken _cancellationToken;

    /// <summary>The engine's function catalog and the database, which every call of the statement resolves against.</summary>
    private readonly SqlFunctionEnvironment _functions;

    /// <summary>Backs <see cref="ScopelessEvaluator"/>.</summary>
    // Ordinary planners retain their original one-reference cache. Sequence planning alone
    // wraps that cache with usage metadata, so adding the SQL surface costs no ordinary bytes.
    private object? _scopelessState;
    private bool _containsLike;
    private bool _containsJsonPath;
    internal bool UsesSqlFunctions { get; set; }

    private SqlExpressionEvaluator? CachedScopelessEvaluator
    {
        get => _scopelessState is SqlSequenceUsage usage ? usage.Evaluator : _scopelessState as SqlExpressionEvaluator;
        set
        {
            if (_scopelessState is SqlSequenceUsage usage) { usage.Evaluator = value; }
            else { _scopelessState = value; }
        }
    }

    private SqlSequenceUsage? SequenceUsage
    {
        get => _scopelessState as SqlSequenceUsage;
        set
        {
            var evaluator = CachedScopelessEvaluator;
            if (value is not null) { value.Evaluator = evaluator; _scopelessState = value; }
            else { _scopelessState = evaluator; }
        }
    }

    /// <summary>Initializes a planner for one statement.</summary>
    /// <param name="catalog">The database's catalog.</param>
    /// <param name="parameters">The statement's parameter values.</param>
    /// <param name="functions">The engine's function catalog and the database; the standard library alone when null.</param>
    /// <param name="cancellationToken">The statement's token, including calls made while binding or evaluating counts and seek bounds.</param>
    /// <param name="statement">The shared execution context whose catalog image is requested by relation binding; null for detached plan inspection.</param>
    internal SqlPlanner(SqlCatalog catalog, IReadOnlyDictionary<string, object?>? parameters, SqlFunctionEnvironment? functions = null,
        CancellationToken cancellationToken = default, SqlStatementContext? statement = null)
    {
        _statementMetrics = statement?.Metrics;
        _catalog = catalog;
        _parameters = parameters;
        _cancellationToken = cancellationToken;
        _functions = statement is { } context ? (functions ?? SqlFunctionEnvironment.Standard).At(context.TransactionStart) : functions ?? SqlFunctionEnvironment.Standard;
    }

    private SqlPlanner(SqlPlanner previous)
        : this(previous._catalog, previous._parameters, previous._functions, previous._cancellationToken)
    {
        _statementMetrics = previous._statementMetrics;
    }

    internal SqlPlan Plan(SqlQueryExpression expression, TransactionSnapshot? snapshot = null,
        int expressionNestingLimit = SqlQueryParserOptions.DefaultExpressionNestingLimit)
        => Plan(expression, snapshot, out _, expressionNestingLimit);

    internal SqlPlan Plan(SqlQueryExpression expression, TransactionSnapshot? snapshot, out SqlProjection[]? copyCasts,
        int expressionNestingLimit = SqlQueryParserOptions.DefaultExpressionNestingLimit)
    {
        copyCasts = null;
        var copyQuery = (expression as SqlCopyToExpression)?.Query;
        if (copyQuery is not null) { expression = copyQuery; }
        var planner = this;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var generation = _catalog.BindingGeneration;
            try
            {
                // Carry visibility on the planning call stack, preserving the ordinary
                // planner's allocation budget. Retry uses this same fixed statement snapshot.
                // DML targets retain the read image too, so definition validation refuses
                // stale writers before they can mutate a replacement owner.
                if (expression is SqlQueryBodyExpression or SqlInsertExpression or SqlUpdateExpression or SqlDeleteExpression or SqlMergeExpression or SqlCreateTableAsExpression)
                {
                    planner.UseTruncateSnapshot(snapshot);
                }
                using var nesting = new SqlFunctionNesting.PlanningScope(expressionNestingLimit);
                var plan = copyQuery is null ? planner.PlanOnce(expression) : planner.PlanCopyQuery(copyQuery, out copyCasts);
                if (_catalog.BindingGeneration == generation)
                {
                    UsesSqlFunctions = planner.UsesSqlFunctions;
                    return plan;
                }
            }
            catch (DatabaseException) when (_catalog.BindingGeneration != generation)
            {
                // A concurrent publication may pair an old table with new index key names.
                // Discard both successful and failed mixed-generation plans before execution.
            }
            // Fresh per-plan state includes scopes, CTEs and subquery slots. Stable planning
            // allocates no catalog capture and retains the stored-query allocation budget.
            planner = new SqlPlanner(this);
        }
    }

    internal SqlPlan? TryBindCached(SqlSelectExpression select, SqlPlanCache.Binding source,
        (ulong Definition, ulong Storage) generation, int expressionNestingLimit)
    {
        // Match Plan's retry boundary, including failures due to a table and
        // its index directory coming from different generations.
        using var nesting = new SqlFunctionNesting.PlanningScope(expressionNestingLimit);
        try
        {
            var result = PlanOnce(select, source);
            return _catalog.BindingGeneration == generation ? result : null;
        }
        catch (DatabaseException) when (_catalog.BindingGeneration != generation) { return null; }
    }

    private SqlPlan PlanOnce(SqlQueryExpression expression, SqlPlanCache.Binding? source = null)
    {
        try
        {
            // Admission excludes sequence, LIKE, JSON, window and subquery
            // state. Syntax and function signatures were validated on the miss.
            if (source is not null) { return PlanSelectCore((SqlSelectExpression)expression, source); }
            var referenced = FindReferencedCommonTables(expression);
            _commonTableState = referenced is null ? null : new CommonTableState(referenced);
            var plan = PlanCore(expression);
            plan.ContainsRecursion = _commonTableState?.HasRecursion == true;
            plan.ContainsLike = _containsLike;
            plan.ContainsJsonPath = _containsJsonPath;
            if (SequenceUsage is { } usage)
            { usage.Evaluator = null; plan = new SqlSequenceScopePlan(plan, usage) { ContainsLike = _containsLike }; }
            return plan;
        }
        catch (SqlEvaluationException exception) when (exception.Diagnostics[0].Start is null && expression.Location is not null)
        {
            throw exception.At(expression.Location);
        }
        catch (SqlPlanningException exception) when (exception.Diagnostics[0].Start is null && expression.Location is not null)
        {
            throw exception.At(expression.Location);
        }
    }

    private SqlPlan PlanCore(SqlQueryExpression expression)
        => expression switch
        {
            SqlInsertExpression { CommonTables.Count: > 0 } insert => PlanCommonTables(insert.CommonTables, insert),
            SqlUpdateExpression { CommonTables.Count: > 0 } update => PlanCommonTables(update.CommonTables, update),
            SqlDeleteExpression { CommonTables.Count: > 0 } delete => PlanCommonTables(delete.CommonTables, delete),
            SqlMergeExpression { CommonTables.Count: > 0 } merge => PlanCommonTables(merge.CommonTables, merge),
            _ => PlanStatementCore(expression),
        };

    private SqlPlan PlanStatementCore(SqlQueryExpression expression)
    {
        SqlSystemViews.EnsureReadOnly(expression);
        EnsureViewTargetReadOnly(expression);
        if (expression is SqlSelectExpression { Locking: not null } locking) { CheckSelectLocking(locking); }
        ValidateFunctionCalls(expression);
        return expression switch
        {
            SqlCreateSequenceExpression or SqlAlterSequenceExpression or SqlDropSequenceExpression => new SqlSequencePlan(expression),
            SqlCreateFunctionExpression or SqlDropFunctionExpression or SqlCreateDomainExpression or SqlDropDomainExpression
                or SqlCreateEnumExpression or SqlAlterEnumExpression or SqlDropTypeExpression
                => new SqlDefinitionPlan(expression),
            SqlQueryBodyExpression query => PlanQuery(query),
            SqlInsertExpression insert => PlanInsert(insert),
            SqlMergeExpression merge => PlanMerge(merge),
            SqlUpdateExpression update => PlanUpdate(update),
            SqlDeleteExpression delete => PlanDelete(delete),
            SqlCreateViewExpression create => PlanCreateView(create),
            SqlDropViewExpression drop => new SqlDropViewPlan(drop.View.SchemaName ?? DefaultSchema, drop.View.TableName, drop.IfExists, drop.Cascade),
            SqlCreateTableExpression create => PlanCreateTable(create),
            SqlCreateTableAsExpression create => PlanCreateTableAs(create),
            SqlCreateSchemaExpression create => new SqlCreateSchemaPlan(create.Name, create.IfNotExists),
            SqlDropTableExpression drop => PlanDropTable(drop),
            SqlTruncateExpression truncate => new SqlTruncatePlan(truncate),
            SqlDropSchemaExpression drop => new SqlDropSchemaPlan(drop.Name, drop.IfExists, drop.Cascade),
            SqlAlterTableExpression alter => PlanAlterTable(alter),
            SqlCreateIndexExpression createIndex => PlanCreateIndex(createIndex),
            SqlDropIndexExpression dropIndex => PlanDropIndex(dropIndex),
            _ => throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.PlannerPlanStatementCoreSqlPlanning, expression.CommandType), expression.Location),
        };
    }

    private SqlPlan PlanQuery(SqlQueryBodyExpression select)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        return select.CommonTables.Count == 0 ? PlanQueryBody(select)
            : PlanCommonTables(select.CommonTables, select);
    }

    /// <summary>Binds a SELECT whose subqueries have already been lowered to value slots.</summary>
    private SqlPlan PlanSelectCore(SqlSelectExpression select, SqlPlanCache.Binding? cached = null)
    {
        CheckTargetList(0, select.Columns.Count, select.Location);
        ValidateNamedWindows(select);
        if (select.Where is not null && ContainsAggregate(select.Where))
        {
            throw new SqlPlanningException("CS05017", ErrorMessages.SqlPlannerPlanSelectCoreSqlPlanning, select.Where?.Location);
        }
        if (select.From.Count == 0)
        {
            return PlanConstantSelect(select);
        }

        var source = cached is null ? ResolveRelation(select.From[0].Table, select) : new SqlRelationSource(cached.First!);
        var table = source.Table;
        var systemView = source.View;
        IReadOnlyList<SqlRelationBinding>? bindings = null;
        IReadOnlyList<SqlCatalogColumn> columns = source.Columns;
        IReadOnlyList<SqlJoinStep> steps = [];
        IReadOnlyList<int>? outputOrdinals = null;
        SqlJoinTree? tree = null;
        if (cached?.Relations is { } relations)
        {
            bindings = relations;
            columns = cached.Columns;
            steps = BindStoredSteps(select, relations, columns);
        }
        else if (select.From.Count > 1 || select.From[0].Joins.Count > 0 || source.Derived is not null || select.From[0].Table is SqlJoinedTableReference)
        {
            bindings = BindJoin(select, source, out columns, out steps, out outputOrdinals, out tree);
        }
        var evaluator = new SqlExpressionEvaluator(columns, _parameters, bindings, defaultCollation: _catalog.DefaultCollation,
            subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants,
            outerScope: OuterScope, outerDependencies: OuterDependencies, relation: select.From[0].Table);

        if (ViewDefinitionBinding is not null) { CaptureViewSelect(select, columns, bindings, outputOrdinals, evaluator); }
        if (select.GroupBy.Count > 0 || select.Having is not null || ProjectsOrOrdersByAggregate(select))
        {
            return PlanGroup(select, table, systemView, columns, bindings, evaluator, steps, tree);
        }

        ValidateWindowDefinitions(select, evaluator);
        if (HasWindows(select)) { return PlanWindowSelect(select, table, systemView, columns, bindings, evaluator, steps, outputOrdinals, tree); }
        var projections = cached?.Projections ?? BindProjections(select.Columns, columns, evaluator, outputOrdinals);

        var where = cached?.Comparisons is { } comparisons
            ? SqlPlanCache.BindComparisons(select.Where, comparisons, _parameters) : null;
        if (where is null && select.Where is not null)
        {
            ValidatePredicate(select.Where, evaluator, "WHERE", _subqueryTypes);
            where = evaluator.BindPredicate(select.Where);
        }

        var orderByProjections = BindOrderByProjections(select, projections, outputOrdinals?.Count ?? columns.Count, evaluator);
        CaptureViewOrdering(select, columns, bindings, evaluator, orderByProjections);
        for (int i = 0; i < select.DistinctOn.Count; i++) { ValidateExpression(select.DistinctOn[i], evaluator, _subqueryTypes, orderByProjections); }
        foreach (var orderBy in select.OrderBy)
        {
            ValidateExpression(orderBy.Expression, evaluator, _subqueryTypes, orderByProjections);
        }

        // Ordering keys that name an output by alias or position read it from the slots that
        // follow the source row during one-pass projection/key evaluation; every other
        // key reads the source row. Only outputs and fixed keys are retained.
        var ordering = BindSelectOrdering(select, evaluator, projections, orderByProjections, columns.Count);

        if (bindings is not null)
        {
            return PushJoinPredicates(new SqlJoinPlan(bindings, columns, steps, projections,
                where, ordering, BindCount(select.Limit, LimitClause(select)),
                BindCount(select.Offset, "OFFSET"), select.IsDistinct,
                orderByProjections) { Tree = tree });
        }

        if (systemView is not null)
        {
            return new SqlSystemViewPlan(systemView, projections, where, ordering,
                BindCount(select.Limit, LimitClause(select)), BindCount(select.Offset, "OFFSET"),
                select.IsDistinct, orderByProjections);
        }

        return new SqlSelectPlan(
            table!,
            projections,
            where,
            ordering,
            BindCount(select.Limit, LimitClause(select)),
            BindCount(select.Offset, "OFFSET"),
            select.IsDistinct,
            SelectOrderedAccessPath(table!, select, projections, ordering, where, evaluator), orderByProjections);
    }

    /// <summary>Resolves a read source and requests the statement's one catalog image at binding time.</summary>
    private SqlRelationSource ResolveRelation(SqlRelationReference reference, SqlSelectExpression? owner = null)
    {
        // The namespace and relational operators share this binding. Constructing a subquery
        // scope must never re-plan a derived body or number its subquery slots again.
        var key = (owner, reference);
        if (_queryScopes is not null && _queryScopes.Relations.TryGetValue(key, out var bound)) { return bound; }
        var source = ResolveRelationCore(reference, owner);
        if (_queryScopes is not null) { _queryScopes.Relations[key] = source; }
        return source;
    }

    private SqlRelationSource ResolveRelationCore(SqlRelationReference reference, SqlSelectExpression? owner)
    {
        if (reference is SqlJoinedTableReference group)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            return ResolveRelation(group.Item.Table, owner);
        }
        if (reference is SqlDerivedTableReference derived)
        {
            if (derived.IsLateral && OuterDependencies is SqlLateralGroupPrefix prefix && ReferenceEquals(owner, prefix.Owner))
            {
                // The first member of an aliased group can read the surrounding prefix.
                return ResolveLateralRelation(derived, prefix.Owner, [], [], null);
            }
            return BindDerivedTable(derived, owner);
        }
        if (reference is SqlTableFunctionReference or SqlValuesReference)
        {
            if (IsLateralInput(reference) && OuterDependencies is SqlLateralGroupPrefix prefix && ReferenceEquals(owner, prefix.Owner))
            { return ResolveLateralRelation(reference, prefix.Owner, [], [], null); }
            return BindRowScan(reference, owner, null);
        }
        var named = (SqlTableReference)reference;
        if (named.SchemaName is null && _commonTableState is { } state)
        {
            if (state.Relations?.TryGetValue(named.TableName, out var commonTable) == true)
            {
                state.Dependencies!.Add(commonTable);
                return new SqlRelationSource(commonTable);
            }
        }
        if (SqlSystemViews.Find(named) is { } view)
        {
            ViewDefinitionBinding?.SystemRelations.Add(named);
            _statementMetrics?.CaptureCatalogSnapshot(_catalog);
            return new SqlRelationSource(view);
        }
        // Tables and views share a namespace. Resolve the stored case first so ordinary
        // queries allocate no encoded view identity, even when the catalog contains views.
        if (TryReadTable(named.SchemaName ?? DefaultSchema, named.TableName, out var readTable))
        {
            ViewDefinitionBinding?.Tables.Add(readTable.ObjectId);
            if (ViewDefinitionBinding is { Rename: { ColumnName: null } rename } binding && rename.Table.ObjectId == readTable.ObjectId)
            { binding.RenamedSources!.Add(named); }
            return new SqlRelationSource(ResolveTable(named));
        }
        if (TryReadView(named.SchemaName ?? DefaultSchema, named.TableName, out var storedView)) { return BindCatalogView(storedView); }
        // Future CTEs are a missing-relation hint, not a catalog shadow (PostgreSQL
        // src/backend/parser/parse_relation.c:1463-1487).
        if (named.SchemaName is null && _commonTableState?.Future?.Contains(named.TableName) == true &&
            !TryReadTable(DefaultSchema, named.TableName, out _))
        {
            throw new SqlPlanningException("CS01026", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.CteForwardReference, named.TableName), owner?.Location);
        }
        return new SqlRelationSource(ResolveTable(named));
    }

    /// <summary>A projection that passes a source column through, with the collation <c>DISTINCT</c> compares it under.</summary>
    private SqlProjection PassThrough(string name, int ordinal, IReadOnlyList<SqlCatalogColumn> columns,
        SqlExpressionEvaluator scope, bool merged = false, bool explicitName = false)
    {
        var output = merged ? scope.MergedColumn(ordinal) : null;
        var column = output?.Column ?? columns[ordinal];
        if (explicitName && column.HasSynthesizedName && name == column.Name && ViewDefinitionBinding is { } binding)
        { binding.NeedsOutputNames = true; }
        // Older frozen stars emitted AS source_name. Their same-name decoration cannot
        // be distinguished from an authored re-alias, so retain provenance conservatively.
        bool ambiguousStoredAlias = ViewDefinitionBinding?.Owner is not null && name == column.Name;
        var value = output?.Value ?? (column.IsVirtual ? scope.BindSourceColumn(ordinal) : null);
        return new(name, value is null ? ordinal : null, null, column.Type.Type)
        {
            Value = value, Collation = new SqlBoundCollation(output is null ? scope.ResolveColumnCollation(ordinal) : column.Collation ?? _catalog.DefaultCollation),
            Metadata = CaptureProjectionMetadata(new SqlCollationCandidate(column.Collation, column.Collation is null ? 0 : 2), column),
            ElementType = column.Type.ElementType?.Type, MaxLength = column.Type.MaxLength, IsNullable = column.IsNullable,
            HasSynthesizedName = (!explicitName || ambiguousStoredAlias) && column.HasSynthesizedName,
        };
    }

    /// <summary>Binds <c>ORDER BY</c> keys in their ordering scope, each with the collation it sorts under.</summary>
    /// <param name="orderBy">The keys.</param>
    /// <param name="scope">The ordering scope (<see cref="SqlExpressionEvaluator.ForOrdering"/>).</param>
    /// <returns>The bound keys.</returns>
    private static IReadOnlyList<SqlBoundOrdering> BindOrdering(IReadOnlyList<SqlOrderByColumn> orderBy, SqlExpressionEvaluator scope, bool collectionAggregate = false)
    {
        if (orderBy.Count == 0)
        {
            return [];
        }

        var ordering = new SqlBoundOrdering[orderBy.Count];
        for (int index = 0; index < ordering.Length; index++)
        {
            if (scope.HasOutputValues) { ValidateOrderingCalls(orderBy[index].Expression, scope); }
            var key = scope.Bind(orderBy[index].Expression, out SqlBoundCollation collation);
            var syntax = orderBy[index];
            if (collectionAggregate && scope.StaticTypeOf(syntax.Expression) == DatabaseType.Json)
            { throw new SqlPlanningException("CS05032", ErrorMessages.JsonAggregateDistinctType, syntax.Expression.Location); }
            bool nullsFirst = collectionAggregate && syntax.NullPlacement == SqlNullPlacement.Default ? syntax.IsDescending : NullsFirst(syntax);
            ordering[index] = new SqlBoundOrdering(key, syntax.IsDescending, nullsFirst, collation);
        }

        return ordering;
    }

    private static bool ValidateOrderingCalls(SqlExpression expression, SqlExpressionEvaluator scope)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (scope.IsBoundValue(expression)) { return scope.IsOutputValue(expression); }
        if (expression is SqlSubqueryExpression or SqlExistsExpression) { return false; }
        bool usesOutput = false;
        foreach (var child in Children(expression)) { usesOutput |= ValidateOrderingCalls(child, scope); }
        if (usesOutput && expression is SqlFunctionCallExpression call) { ResolveCall(call, scope); }
        if (usesOutput) { ValidateBooleanPositions(expression, scope, null, null); }
        return usesOutput;
    }

    // ── Bound access-path candidates and deterministic tie-break ──────

    /// <summary>
    /// Picks a statement's access path: an index seek when the WHERE clause has
    /// sargable predicates on an index's leading key columns, the per-object
    /// scan otherwise. Binding initially prefers the longest equality prefix; ties
    /// prefer a usable range bound, then uniqueness, then name (deterministic).
    /// Statement-local probe costing can then rank the compatible alternatives.
    /// The full WHERE always remains the residual predicate, so a wrong-looking
    /// choice can cost performance but never correctness.
    /// </summary>
    private SqlAccessPath SelectAccessPath(SqlCatalogTable table, SqlExpression? where, SqlExpressionEvaluator? scope = null)
        => SelectAccessPath(table, where, scope, out _);

    private SqlAccessPath SelectAccessPath(SqlCatalogTable table, SqlExpression? where, SqlExpressionEvaluator? scope,
        out Dictionary<int, List<(SqlBinaryOperator Op, object? Value)>>? predicates)
        => SelectAccessPath(table, where is null ? [] : [where], scope, out predicates);

    // A caller may supply only the conjuncts applicable to its input and that input's scope.
    // Keep predicate collection independent of SELECT/DML binding (and of future join pushdown).
    private SqlAccessPath SelectAccessPath(SqlCatalogTable table, IReadOnlyList<SqlExpression> conjuncts, SqlExpressionEvaluator? scope)
        => SelectAccessPath(table, conjuncts, scope, out _);

    private SqlAccessPath SelectAccessPath(SqlCatalogTable table, IReadOnlyList<SqlExpression> conjuncts, SqlExpressionEvaluator? scope,
        out Dictionary<int, List<(SqlBinaryOperator Op, object? Value)>>? predicates)
    {
        predicates = null;
        if (_queryScopes?.DeferQueryEvaluation == true || ViewDefinitionBinding is not null || _inferringTableOutput && !_tableAsWithData || conjuncts.Count == 0 || _commonTableState?.BindingUnused == true)
        {
            return SqlScanPath.Instance;
        }

        var indexes = ReadIndexes(table.ObjectId);

        if (indexes.Count == 0)
        {
            return SqlScanPath.Instance;
        }

        // Top-level AND conjuncts → per-column sargable predicates.
        predicates = new Dictionary<int, List<(SqlBinaryOperator Op, object? Value)>>();
        foreach (var conjunct in conjuncts) { CollectSargablePredicates(table, conjunct, predicates, scope); }

        if (predicates.Count == 0 && !HasPartialIndexes(indexes))
        {
            return SqlScanPath.Instance;
        }

        IReadOnlyList<SqlBoundExpression>? restrictions = null;
        if (HasPartialIndexes(indexes))
        {
            scope ??= new SqlExpressionEvaluator(table.Columns, _parameters, defaultCollation: _catalog.DefaultCollation,
                subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken, foldConstants: false);
            restrictions = conjuncts.Select(scope.BindPredicate).ToArray();
        }
        return SelectAccessPath(table, predicates, indexes, restrictions);
    }

    /// <summary>Shares seek ranking with join inputs whose restrictions are already bound.</summary>
    private SqlAccessPath SelectAccessPath(SqlCatalogTable table,
        Dictionary<int, List<(SqlBinaryOperator Op, object? Value)>> predicates, IReadOnlyList<SqlCatalogIndex>? indexes = null,
        IReadOnlyList<SqlBoundExpression>? restrictions = null, int offset = 0)
    {
        if (_queryScopes?.DeferQueryEvaluation == true || ViewDefinitionBinding is not null || _inferringTableOutput && !_tableAsWithData || predicates.Count == 0 && restrictions is null || _commonTableState?.BindingUnused == true)
        {
            return SqlScanPath.Instance;
        }
        indexes ??= ReadIndexes(table.ObjectId);
        SqlIndexSeekPath? best = null;
        List<SqlIndexSeekPath>? alternatives = null;
        SqlIndexSeekPath? firstCandidate = null;
        int bestPrefix = -1;
        bool bestHasRange = false;

        foreach (var index in indexes.OrderBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (index.Analyzer is not null) { continue; }
            string? proof = null;
            bool requiresSeparateSeekKey = false;
            if (index.Predicate is not null)
            {
                if (restrictions is null ||
                    ProvePartialIndex(table, index, restrictions, out requiresSeparateSeekKey, offset) is not { } proven) { continue; }
                proof = proven;
            }
            var seek = TryBuildSeek(table, index, predicates, out int prefixLength, out bool hasRange);

            if (seek is null)
            {
                // Array and JSONB operators can prove membership but need a separate seek key.
                if (proof is null || requiresSeparateSeekKey) { continue; }
                seek = new SqlIndexSeekPath(index, [], null, null);
            }

            if (proof is not null) { seek = new SqlPartialIndexSeekPath(index, seek.EqualityValues, seek.Lower, seek.Upper, proof); }
            if (firstCandidate is null) { firstCandidate = seek; }
            else
            {
                alternatives ??= [firstCandidate];
                alternatives.Add(seek);
            }

            bool better =
                prefixLength > bestPrefix
                || (prefixLength == bestPrefix && hasRange && !bestHasRange)
                || (prefixLength == bestPrefix && hasRange == bestHasRange && index.IsUnique && best is { Index.IsUnique: false });

            if (better)
            {
                best = seek;
                bestPrefix = prefixLength;
                bestHasRange = hasRange;
            }
        }

        if (best is not null && alternatives is not null) { best.Cost = new(alternatives); }
        return (SqlAccessPath?)best ?? SqlScanPath.Instance;
    }

    /// <summary>
    /// Builds a seek over one index from the collected predicates: the longest
    /// equality prefix over the leading key columns, plus range bounds on the
    /// following key column when its type's evaluator order provably matches the
    /// codec's byte order. Returns null when the index contributes nothing.
    /// </summary>
    private SqlIndexSeekPath? TryBuildSeek(
        SqlCatalogTable table,
        SqlCatalogIndex index,
        Dictionary<int, List<(SqlBinaryOperator Op, object? Value)>> predicates,
        out int prefixLength,
        out bool hasRange)
    {
        prefixLength = 0;
        hasRange = false;

        var equalityValues = new List<object?>();

        foreach (string columnName in index.ColumnNames)
        {
            int ordinal = FindColumnOrdinal(table, columnName);

            if (!predicates.TryGetValue(ordinal, out var columnPredicates))
            {
                break;
            }

            object? equality = null;
            bool hasEquality = false;

            foreach (var (op, value) in columnPredicates)
            {
                if (op == SqlBinaryOperator.Equal)
                {
                    equality = value;
                    hasEquality = true;
                    break;
                }
            }

            if (!hasEquality)
            {
                // No equality on this key column: a range bound here ends the seek.
                if (IsRangeSargable(table.Columns[ordinal].Type.Type))
                {
                    SqlSeekBound? lower = null;
                    SqlSeekBound? upper = null;

                    foreach (var (op, value) in columnPredicates)
                    {
                        switch (op)
                        {
                            case SqlBinaryOperator.GreaterThan:
                                lower = Tighter(lower, new SqlSeekBound(value, Inclusive: false), isLower: true, table.Columns[ordinal].Collation ?? _catalog.DefaultCollation);
                                break;
                            case SqlBinaryOperator.GreaterOrEqual:
                                lower = Tighter(lower, new SqlSeekBound(value, Inclusive: true), isLower: true, table.Columns[ordinal].Collation ?? _catalog.DefaultCollation);
                                break;
                            case SqlBinaryOperator.LessThan:
                                upper = Tighter(upper, new SqlSeekBound(value, Inclusive: false), isLower: false, table.Columns[ordinal].Collation ?? _catalog.DefaultCollation);
                                break;
                            case SqlBinaryOperator.LessOrEqual:
                                upper = Tighter(upper, new SqlSeekBound(value, Inclusive: true), isLower: false, table.Columns[ordinal].Collation ?? _catalog.DefaultCollation);
                                break;
                        }
                    }

                    if (lower is not null || upper is not null)
                    {
                        prefixLength = equalityValues.Count;
                        hasRange = true;
                        return new SqlIndexSeekPath(index, equalityValues, lower, upper);
                    }
                }

                break;
            }

            equalityValues.Add(equality);
        }

        if (equalityValues.Count == 0)
        {
            return null;
        }

        prefixLength = equalityValues.Count;
        return new SqlIndexSeekPath(index, equalityValues, Lower: null, Upper: null);
    }

    /// <summary>
    /// Keeps the tighter of two candidate bounds (the residual predicate makes
    /// either choice correct; tighter just reads fewer entries).
    /// </summary>
    private static SqlSeekBound? Tighter(SqlSeekBound? current, SqlSeekBound candidate, bool isLower, Collation collation)
    {
        if (current is null || current.Value.Value is null || candidate.Value is null)
        {
            return candidate;
        }

        int comparison = SqlExpressionEvaluator.Compare(candidate.Value, current.Value.Value, collation);
        bool candidateTighter = isLower ? comparison > 0 : comparison < 0;
        return candidateTighter ? candidate : current;
    }

    /// <summary>
    /// Walks the WHERE clause's top-level AND conjuncts and collects sargable
    /// comparisons: <c>column op comparand</c> (either side) where the comparand
    /// is plan-time evaluable (no column references), non-null, and coercible to
    /// the column's storage type, plus <c>column BETWEEN low AND high</c> as its
    /// two bounds. Everything else is left to the residual predicate.
    /// </summary>
    private void CollectSargablePredicates(
        SqlCatalogTable table,
        SqlExpression expression,
        Dictionary<int, List<(SqlBinaryOperator Op, object? Value)>> predicates, SqlExpressionEvaluator? scope = null)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlLogicalExpression { Operator: SqlLogicalOperator.And } conjunction)
        {
            // Every term of the chain at one level; a parenthesized conjunction among them is a
            // nested chain whose terms are just as mandatory.
            foreach (var term in conjunction.Operands)
            {
                CollectSargablePredicates(table, term, predicates, scope);
            }
            return;
        }

        if (expression is SqlBetweenExpression { IsNegated: false } between &&
            UnwrapCollation(between.Operand) is SqlColumnReferenceExpression)
        {
            TryAddPredicate(table, between.Operand, SqlBinaryOperator.GreaterOrEqual, between.Low, predicates, scope: scope);
            TryAddPredicate(table, between.Operand, SqlBinaryOperator.LessOrEqual, between.High, predicates, scope: scope);
            return;
        }

        if (expression is not SqlBinaryExpression binary)
        {
            return;
        }

        switch (binary.Operator)
        {
            case SqlBinaryOperator.Equal:
            case SqlBinaryOperator.LessThan:
            case SqlBinaryOperator.LessOrEqual:
            case SqlBinaryOperator.GreaterThan:
            case SqlBinaryOperator.GreaterOrEqual:
                break;
            default:
                return;
        }

        if (UnwrapCollation(binary.Left) is SqlColumnReferenceExpression)
        {
            TryAddPredicate(table, binary.Left, binary.Operator, binary.Right, predicates, scope: scope);
        }
        else if (UnwrapCollation(binary.Right) is SqlColumnReferenceExpression)
        {
            TryAddPredicate(table, binary.Right, Flip(binary.Operator), binary.Left, predicates, columnOnLeft: false, scope: scope);
        }
    }

    /// <summary>Removes only COLLATE wrappers when recognizing a direct key reference.</summary>
    private static SqlExpression UnwrapCollation(SqlExpression expression)
    {
        while (expression is SqlCollateExpression collate)
        {
            expression = collate.Operand;
        }
        return expression;
    }

    private static SqlBinaryOperator Flip(SqlBinaryOperator op) => op switch
    {
        SqlBinaryOperator.LessThan => SqlBinaryOperator.GreaterThan,
        SqlBinaryOperator.LessOrEqual => SqlBinaryOperator.GreaterOrEqual,
        SqlBinaryOperator.GreaterThan => SqlBinaryOperator.LessThan,
        SqlBinaryOperator.GreaterOrEqual => SqlBinaryOperator.LessOrEqual,
        _ => op,
    };

    private void TryAddPredicate(
        SqlCatalogTable table,
        SqlExpression columnExpression,
        SqlBinaryOperator op,
        SqlExpression comparand,
        Dictionary<int, List<(SqlBinaryOperator Op, object? Value)>> predicates,
        bool columnOnLeft = true, SqlExpressionEvaluator? scope = null)
    {
        var evaluator = scope ?? new SqlExpressionEvaluator(table.Columns, _parameters, defaultCollation: _catalog.DefaultCollation, functions: _functions, cancellationToken: _cancellationToken);
        if (evaluator.ReferencesTableColumn(comparand) || RequiresRuntimeEvaluation(comparand, indexBound: true))
        {
            return;
        }

        var column = (SqlColumnReferenceExpression)UnwrapCollation(columnExpression);
        int ordinal;
        try
        {
            ordinal = evaluator.ResolveColumn(column);
            // An enclosing column can filter this child's rows, but cannot narrow its index.
            if (ordinal < 0) { return; }
            if ((table.Columns[ordinal].Type.ElementType ?? table.Columns[ordinal].Type).Type is DatabaseType.String or DatabaseType.Character or DatabaseType.Json)
            {
                var indexedCollation = table.Columns[ordinal].Collation ?? _catalog.DefaultCollation;
                var effectiveCollation = columnOnLeft ? evaluator.ResolveCollation(columnExpression, comparand)
                    : evaluator.ResolveCollation(comparand, columnExpression);
                if (!indexedCollation.IsIndexBacked || effectiveCollation != indexedCollation)
                {
                    return; // Different equivalence/order would omit rows before residual evaluation.
                }
            }
        }
        catch (DatabaseException)
        {
            return; // resolution errors belong to validation, not access-path selection
        }

        object? value;
        try
        {
            value = new SqlExpressionEvaluator(Array.Empty<SqlCatalogColumn>(), _parameters, defaultCollation: _catalog.DefaultCollation, functions: _functions, cancellationToken: _cancellationToken)
                .Evaluate(comparand, Array.Empty<object?>());
            if (table.Columns[ordinal].Type.Type == DatabaseType.Character
                && UnwrapCollation(comparand) is SqlLiteralExpression or SqlParameterExpression)
            {
                value = SqlCharacter.Input(value, DatabaseType.Character);
            }
            object? storageValue = SqlPlanExecutor.CoerceForColumn(value, table.Columns[ordinal]);
            if (value is string && storageValue is SqlArray or SqlEnumValue) { value = storageValue; }
            // A rounded bound can exclude qualifying rows before residual evaluation
            // (e.g. an INT key > CAST('1.5' AS DECIMAL) must still include 2).
            if (value is not null && storageValue is not null &&
                SqlExpressionEvaluator.Compare(value, storageValue) != 0)
            {
                return;
            }
            value = storageValue;
        }
        catch (DatabaseException)
        {
            return; // not plan-time evaluable, or not coercible: leave it to the residual
        }

        if (value is null)
        {
            // A null comparand can never satisfy a comparison (SQL three-valued
            // logic); the scan's residual evaluation yields the same empty
            // result without special-casing keys.
            return;
        }

        if (op != SqlBinaryOperator.Equal && !IsRangeSargable(table.Columns[ordinal].Type.Type))
        {
            return;
        }

        // Retain the existing conservative signed-zero probe admission. SQL keys
        // now canonicalize zero signs (#1631); widening the predicate matrix is separate work.
        if (value is double doubleValue && doubleValue == 0d || value is float floatValue && floatValue == 0f)
        {
            return;
        }

        if (!predicates.TryGetValue(ordinal, out var list))
        {
            list = new List<(SqlBinaryOperator, object?)>();
            predicates[ordinal] = list;
        }

        list.Add((op, value));
    }

    /// <summary>
    /// Range seeks require evaluator order to match encoded byte order. String
    /// predicates also pass the effective-collation compatibility check above.
    /// Guid, binary and JSON remain equality-only. Floating range admission stays
    /// conservative in this run, although SQL key order now matches the comparer (#1631).
    /// </summary>
    private static bool IsRangeSargable(DatabaseType type) => type switch
    {
        DatabaseType.Array or DatabaseType.Boolean or DatabaseType.String or DatabaseType.Character
            or DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64
            or DatabaseType.Decimal or DatabaseType.JsonBinary
            or DatabaseType.Date or DatabaseType.Time or DatabaseType.DateTime
            or DatabaseType.DateTimeOffset or DatabaseType.TimeSpan => true,
        _ => false,
    };

    private SqlPlan PlanInsert(SqlInsertExpression insert)
    {
        if (!insert.IsDefaultValues && insert.SelectSource is null && (insert.Values is null || insert.Values.Count == 0))
        {
            throw new SqlPlanningException("CS05013", ErrorMessages.SqlPlannerPlanInsertSqlPlanning, insert.Location);
        }

        var table = ResolveTable(insert.Table);
        RecordIdentityUsage(table);

        IReadOnlyList<int> targetOrdinals;

        if (insert.Columns is null)
        {
            // PostgreSQL's implicit list is the first N live attributes. A generated
            // attribute within that prefix still consumes a DEFAULT position.
            int width = table.HasGeneratedColumns && insert.Values is { Count: > 0 }
                ? Math.Min(table.Columns.Count, insert.Values[0].Count) : table.Columns.Count;
            targetOrdinals = Enumerable.Range(0, width).ToList();
        }
        else
        {
            var ordinals = new List<int>(insert.Columns.Count);
            foreach (string name in insert.Columns)
            {
                int ordinal = FindColumnOrdinal(table, name);
                if (ordinals.Contains(ordinal))
                {
                    throw new SqlPlanningException("CS01019", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlPlannerPlanInsertSqlPlanning2, name), insert.Location);
                }
                ordinals.Add(ordinal);
            }
            targetOrdinals = ordinals;
        }

        for (int index = 0; index < targetOrdinals.Count && !insert.IsDefaultValues; index++)
        {
            var column = table.Columns[targetOrdinals[index]];
            if (table.HasGeneratedColumns && insert.SelectSource is not null) { continue; }
            if (column.Generation is not null)
            {
                foreach (var row in insert.Values!)
                {
                    if (index < row.Count) { ValidateGeneratedWrite(column, row[index]); }
                }
            }
            if (column.Identity is not { IsAlways: true } || insert.Overriding != SqlIdentityOverride.None) { continue; }
            if (insert.SelectSource is not null)
            {
                throw SqlPlanningException.IdentityViolation(column.Name, ErrorMessages.IdentityInsertForbidden);
            }
            foreach (var row in insert.Values!)
            {
                if (index < row.Count && row[index] is not SqlDefaultExpression)
                {
                    throw SqlPlanningException.IdentityViolation(column.Name, ErrorMessages.IdentityInsertForbidden);
                }
            }
        }
        var returning = BindReturning(insert.Returning, table, insert.Table);
        var onConflict = BindOnConflict(insert, table);
        if (insert.SelectSource is not null)
        {
            var plan = PlanInsertSelect(table, targetOrdinals, insert.SelectSource, insert.Overriding, insert.Columns is null);
            return plan with { Returning = returning, OnConflict = onConflict };
        }

        if (insert.IsDefaultValues)
        {
            // Validate any column list above, then omit every column through the shared INSERT path.
            return InsertPlan(table, [], [Array.Empty<SqlBoundExpression>()], insert.Overriding, returning, onConflict);
        }

        foreach (var row in insert.Values!)
        {
            if (row.Count != targetOrdinals.Count)
            {
                throw new SqlPlanningException("CS05013",
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.InsertRowWidth, row.Count, targetOrdinals.Count), insert.Location);
            }
        }

        var valueQueries = _queryScopes?.HasDmlValueSubquery == true
            ? BindActionQueries(insert.Values!.SelectMany(row => row), null, ScopelessEvaluator, scalarValues: true)
            : null;

        // A VALUES row is evaluated once, against no row, before anything is written; every
        // row is checked here so a bad expression in a later row fails before the first one
        // is inserted (#1165).
        foreach (var row in insert.Values!)
        {
            foreach (var value in row)
            {
                if (value is not SqlDefaultExpression)
                {
                    ValidateScopelessExpression(value, insertValuesClause, "INSERT ... SELECT to read values from a table");
                }
            }
        }

        // Bound with no columns in scope, like the validation above: no reference can resolve to
        // an ordinal the empty row the executor evaluates them against does not have.
        var rows = new SqlBoundExpression[insert.Values!.Count][];
        for (int index = 0; index < rows.Length; index++)
        {
            var row = insert.Values[index];
            var bound = new SqlBoundExpression[row.Count];
            for (int ordinal = 0; ordinal < bound.Length; ordinal++)
            {
                var expression = row[ordinal];
                bool ignored = insert.Overriding == SqlIdentityOverride.User && table.Columns[targetOrdinals[ordinal]].Identity is not null && expression is not SqlDefaultExpression;
                var value = expression is SqlDefaultExpression ? SqlBoundDefaultItem.Instance
                    : ignored ? ScopelessEvaluator.BindIgnoredIdentityInput(expression) : ScopelessEvaluator.Bind(expression);
                if (ignored)
                {
                    ValidateIgnoredIdentityInput(table.Columns[targetOrdinals[ordinal]], ScopelessEvaluator.StaticTypeOf(expression), value, expression);
                    value = SqlBoundDefaultItem.Instance;
                }
                if (expression is not SqlDefaultExpression && table.Columns[targetOrdinals[ordinal]].Enum is { } type)
                {
                    value = ScopelessEvaluator.BindEnum(expression, value, type);
                }
                bound[ordinal] = value;
            }

            rows[index] = bound;
        }

        var input = InsertPlan(table, targetOrdinals, rows, insert.Overriding, returning, onConflict);
        return valueQueries is null ? input : WrapSubqueries(input, valueQueries);
    }

    /// <summary>
    /// Validates a VALUES item or pagination count against an empty outer row. Its scalar
    /// subqueries have already bound their own FROM items and supply typed slots here.
    /// </summary>
    /// <remarks>
    /// A direct column reference, including one under an aggregate, sign or CAST, reports
    /// the missing column scope before operator validation.
    /// </remarks>
    /// <param name="expression">The expression to validate.</param>
    /// <param name="clause">The clause, as diagnostics name it.</param>
    /// <param name="alternative">The clause's own way to read table columns, or null when it has none.</param>
    /// <exception cref="SqlEvaluationException">
    /// The expression references a column (<c>CS01005</c>), or signs an operand the plan
    /// already knows is not a number (<c>CS02003</c>).
    /// </exception>
    /// <exception cref="DatabaseException">
    /// The expression contains an aggregate, <c>*</c> or a subquery without a bound slot.
    /// </exception>
    private void ValidateScopelessExpression(SqlExpression expression, string clause, string? alternative = null)
    {
        RejectColumnReferences(expression, clause, alternative);
        if (ContainsAggregate(expression))
        {
            throw new SqlPlanningException("CS05017", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ScopelessExpressionSqlPlanning, clause), expression.Location);
        }
        if (ContainsStar(expression))
        {
            throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ScopelessExpressionSqlPlanning2, clause), expression.Location);
        }

        ValidateExpression(expression, ScopelessEvaluator, _subqueryTypes);
    }

    /// <summary>
    /// The empty column scope that VALUES rows and LIMIT/OFFSET counts bind and evaluate against,
    /// created on first use and shared by the statement.
    /// </summary>
    private SqlExpressionEvaluator ScopelessEvaluator => CachedScopelessEvaluator ??=
        new SqlExpressionEvaluator(Array.Empty<SqlCatalogColumn>(), _parameters, defaultCollation: _catalog.DefaultCollation, subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants);

    /// <summary>Whether <c>*</c> appears anywhere in an expression, outside a subquery.</summary>
    /// <param name="expression">The expression to search.</param>
    /// <returns><see langword="true"/> when the expression contains <c>*</c>.</returns>
    internal static bool ContainsStar(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return expression is SqlStarExpression or SqlQualifiedStarExpression || Children(expression).Any(ContainsStar);
    }

    /// <summary>Rejects the first column reference in an expression, outside a subquery.</summary>
    /// <param name="expression">The expression to search.</param>
    /// <param name="clause">The clause, as diagnostics name it.</param>
    /// <param name="alternative">The clause's own way to read table columns, or null when it has none.</param>
    /// <exception cref="SqlEvaluationException">The expression references a column (<c>CS01005</c>).</exception>
    internal static void RejectColumnReferences(SqlExpression expression, string clause, string? alternative)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlColumnReferenceExpression column)
        {
            throw SqlEvaluationException.ColumnReferenceNotAllowed(SqlExpressionEvaluator.ColumnName(column), clause, alternative).At(column.Location);
        }

        foreach (var child in Children(expression))
        {
            RejectColumnReferences(child, clause, alternative);
        }
    }

    /// <summary>Binds an UPDATE: each assignment's target column and value, and the row filter.</summary>
    /// <remarks>
    /// UPDATE writes one row at a time, so no group exists for an aggregate to summarize: an
    /// aggregate in an assignment or the WHERE filter fails while planning, as PostgreSQL's parse
    /// analysis rejects one in <c>EXPR_KIND_UPDATE_SOURCE</c> and <c>EXPR_KIND_WHERE</c>
    /// (<c>check_agglevels_and_constraints</c>, <c>src/backend/parser/parse_agg.c</c>, SQLSTATE
    /// 42803). Without the check the statement succeeded over an empty table and failed per row
    /// over a populated one. The search treats a subquery as opaque, since an aggregate there
    /// summarizes the subquery's own rows. WHERE and SET children bind to typed slots over
    /// the original target row, or the target/source association of an UPDATE FROM.
    /// </remarks>
    /// <exception cref="DatabaseException">An assignment or the filter contains an aggregate.</exception>
    private SqlPlan PlanUpdate(SqlUpdateExpression update)
    {
        var (table, evaluator, source, queries) = BindDmlSources(update.Table, update.From, update.Where, update);
        RecordReferentialSequenceUsage(table, deleting: false);
        if (_queryScopes?.HasDmlValueSubquery == true)
        {
            var values = BindActionQueries(update.Assignments.Select(assignment => assignment.Value),
                update.Table, evaluator, scalarValues: true, scopeId: queries.Count == 0 ? null : queries[0].ScopeId);
            queries = queries.Count == 0 ? values : queries.Concat(values).ToArray();
        }

        var assignments = new List<(int Ordinal, SqlBoundExpression Value)>(update.Assignments.Count);
        var assigned = new HashSet<int>();
        foreach (var assignment in update.Assignments)
        {
            int ordinal = FindColumnOrdinal(table, assignment.ColumnName);
            // PostgreSQL rewriteHandler.c:1168 rejects repeated whole-column assignments.
            if (!assigned.Add(ordinal))
            {
                throw new SqlPlanningException("CS01019", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.DuplicateAssignment, assignment.ColumnName), assignment.Value.Location);
            }
            ValidateGeneratedWrite(table.Columns[ordinal], assignment.Value);
            if (table.Columns[ordinal].Identity is { IsAlways: true } && assignment.Value is not SqlDefaultExpression)
            {
                throw SqlPlanningException.IdentityViolation(assignment.ColumnName, ErrorMessages.IdentityUpdateForbidden);
            }
            if (assignment.Value is SqlDefaultExpression)
            {
                RecordColumnSequenceUsage(table, table.Columns[ordinal]);
                assignments.Add((ordinal, SqlBoundDefaultItem.Instance));
                continue;
            }
            if (ContainsAggregate(assignment.Value))
            {
                throw new SqlPlanningException("CS05017", ErrorMessages.SqlPlannerPlanUpdateSqlPlanning, assignment.Value.Location ?? update.Location);
            }
            ValidateExpression(assignment.Value, evaluator, _subqueryTypes);
            var value = evaluator.Bind(assignment.Value);
            assignments.Add((ordinal, table.Columns[ordinal].Enum is { } type
                ? evaluator.BindEnum(assignment.Value, value, type) : value));
        }

        SqlBoundExpression? where = null;
        if (update.Where is not null)
        {
            RejectAggregateInDmlWhere(update.Where);
            ValidatePredicate(update.Where, evaluator, "WHERE", _subqueryTypes);
            where = evaluator.BindPredicate(update.Where);
        }

        var input = new SqlUpdatePlan(table, assignments, where,
            source is null ? SelectAccessPath(table, update.Where, evaluator) : SqlScanPath.Instance)
        {
            Source = source is null ? null : source with { Associations = PlanDmlAssociations(source.Associations, where) },
            Returning = source is null ? BindReturning(update.Returning, table, update.Table)
                : BindSourceReturning(update.Returning, source, update.Table),
        };
        return WrapSubqueries(input, queries);
    }

    /// <summary>Binds a DELETE's row filter.</summary>
    /// <remarks>An aggregate in the filter fails while planning, as in UPDATE (see <see cref="PlanUpdate"/>).</remarks>
    /// <exception cref="DatabaseException">The filter contains an aggregate.</exception>
    private SqlPlan PlanDelete(SqlDeleteExpression delete)
    {
        var (table, evaluator, source, queries) = BindDmlSources(delete.Table, delete.Using, delete.Where, delete);
        RecordReferentialSequenceUsage(table);

        SqlBoundExpression? where = null;
        if (delete.Where is not null)
        {
            RejectAggregateInDmlWhere(delete.Where);
            ValidatePredicate(delete.Where, evaluator, "WHERE", _subqueryTypes);
            where = evaluator.BindPredicate(delete.Where);
        }

        var input = new SqlDeletePlan(table, where,
            source is null ? SelectAccessPath(table, delete.Where, evaluator) : SqlScanPath.Instance)
        {
            Source = source is null ? null : source with { Associations = PlanDmlAssociations(source.Associations, where) },
            Returning = source is null ? BindReturning(delete.Returning, table, delete.Table)
                : BindSourceReturning(delete.Returning, source, delete.Table),
        };
        return WrapSubqueries(input, queries);
    }

    /// <summary>
    /// Rejects an aggregate in an UPDATE or DELETE filter. Unlike a SELECT's WHERE, the message
    /// suggests no HAVING, which these statements do not have.
    /// </summary>
    /// <param name="where">The statement's WHERE filter.</param>
    /// <exception cref="DatabaseException">The filter contains an aggregate.</exception>
    private void RejectAggregateInDmlWhere(SqlExpression where)
    {
        if (ContainsAggregate(where))
        {
            throw new SqlPlanningException("CS05017", ErrorMessages.RejectAggregateInDmlWhereSqlPlanning, where.Location);
        }
    }

    private SqlCreateTablePlan PlanCreateTable(SqlCreateTableExpression create)
    {
        string schema = SqlNamespaces.Require(_catalog, create.Table.SchemaName ?? DefaultSchema).Name;
        var columns = new List<SqlCatalogColumn>(create.Columns.Count);
        var primaryKey = new List<string>();
        bool hasIdentity = false;
        bool generated = false;
        foreach (var definition in create.Columns)
        {
            var type = ResolveColumnType(definition);
            var typeInfo = type.Storage;

            var identity = ResolveIdentity(definition, typeInfo, hasIdentity);
            hasIdentity |= identity is not null;
            generated |= definition.GenerationExpression is not null;
            string? defaultLiteral = identity is null && definition.GenerationExpression is null ? ResolveDefaultLiteral(definition, $"{schema}.{create.Table.TableName}") : null;

            // PRIMARY KEY columns are implicitly NOT NULL.
            bool nullable = definition.IsNullable && !definition.IsPrimaryKey && identity is null;
            columns.Add(new SqlCatalogColumn(definition.ColumnName, typeInfo, nullable, defaultLiteral,
                ResolveColumnCollation(definition, typeInfo), type.IsDomain ? type.Name : null, DefaultCalls(defaultLiteral), identity) { Enum = type.Enum });

            if (definition.IsPrimaryKey)
            {
                primaryKey.Add(definition.ColumnName);
            }
        }

        foreach (var constraint in create.Constraints.Where(c => c.Kind == SqlConstraintKind.PrimaryKey))
        {
            foreach (string column in constraint.Columns)
            {
                if (!primaryKey.Contains(column, StringComparer.OrdinalIgnoreCase))
                {
                    primaryKey.Add(column);
                }
            }
        }
        for (int i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            if (primaryKey.Contains(column.Name, StringComparer.OrdinalIgnoreCase))
            {
                columns[i] = new SqlCatalogColumn(column.Name, column.Type, false, column.DefaultLiteral, column.Collation, column.DomainName, column.DefaultFunctionCalls, column.Identity, column.MissingValueLiteral) { RecastDefault = column.RecastDefault, Enum = column.Enum };
            }
        }
        if (generated)
        {
            var provisional = new SqlCatalogTable(0, schema, create.Table.TableName, columns, primaryKey);
            for (int i = 0; i < columns.Count; i++)
            {
                if (create.Columns[i].GenerationExpression is { } expression)
                {
                    columns[i] = PlanGeneration(provisional, i, expression, create.Columns[i].IsVirtual, create.Columns);
                }
            }
        }
        return new SqlCreateTablePlan(schema, create.Table.TableName, columns, primaryKey, create.IfNotExists, create.Constraints);
    }

    /// <summary>
    /// Rejects unevaluated schema expressions before a DDL plan can mutate the catalog, and
    /// renders a literal DEFAULT as the canonical SQL text the catalog stores.
    /// </summary>
    /// <param name="definition">The parsed column definition.</param>
    /// <param name="table">The schema-qualified table name, for diagnostics.</param>
    /// <returns>The canonical DEFAULT text, or null when the column declares none (or <c>DEFAULT NULL</c>).</returns>
    private string? ResolveDefaultLiteral(SqlColumnDefinition definition, string table)
    {
        var type = ResolveColumnType(definition);
        if (definition.DefaultValue is null)
        {
            return type.DefaultLiteral;
        }
        return ResolveDefaultLiteral(definition.DefaultValue, type, definition.ColumnName, table);
    }

    internal static bool MayUseArraySyntax(SqlExpression expression) =>
        expression is SqlArrayExpression or SqlSubqueryExpression { IsArray: true } or SqlArraySubscriptExpression or SqlQuantifiedArrayComparisonExpression
            or SqlCastExpression { TargetTypeInfo.Type: DatabaseType.Array }
            or SqlBinaryExpression { Operator: SqlBinaryOperator.DoubleAmpersand } ||
        expression is SqlFunctionCallExpression call && SqlArrayFunction.IsName(call.FunctionName);

    internal static void RefuseStoredArray(SqlExpression expression, IReadOnlyList<SqlCatalogColumn>? columns = null)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        // The shared && spelling alone proves nothing about the operand
        // types. The recursive walk checks array operands and columns below.
        if (expression is not SqlBinaryExpression { Operator: SqlBinaryOperator.DoubleAmpersand } && MayUseArraySyntax(expression))
        {
            throw new SqlPlanningException("CK00001", ErrorMessages.ArrayUnsupported, expression.Location);
        }
        if (expression is SqlColumnReferenceExpression column && columns is not null)
        {
            foreach (var item in columns)
            {
                if (item.Type.Type == DatabaseType.Array && item.Name.Equals(column.ColumnName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SqlPlanningException("CK00001", ErrorMessages.ArrayUnsupported, expression.Location);
                }
            }
        }
        foreach (var child in Children(expression)) { RefuseStoredArray(child, columns); }
    }

    private string? ResolveDefaultLiteral(SqlExpression expression, SqlType type, string columnName, string table)
    {
        if (SqlSequenceDefault.IsCandidate(expression))
        {
            var sequence = SqlSequenceDefault.Resolve(_catalog, expression);
            (SequenceUsage ??= new()).Names.Add(sequence.ObjectId);
            if (!CanAssignInsertType(DatabaseType.Int64, type.Storage.Type))
            { throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture, ErrorMessages.DefaultTypeIncompatible, columnName, DatabaseType.Int64, type.Storage.Type), expression.Location); }
            if (expression is SqlNextValueExpression) { return SqlExpressionRenderer.Render(expression); }
            return "nextval(" + sequence.ObjectId.ToString(CultureInfo.InvariantCulture) + ")";
        }
        if (expression is SqlLiteralExpression { LiteralType: SqlLiteralType.Null })
        {
            return type.DefaultLiteral is null ? null : "NULL";
        }
        if (expression is SqlLiteralExpression typed)
        {
            DatabaseType? literalType = typed.LiteralType switch
            {
                SqlLiteralType.Date => DatabaseType.Date, SqlLiteralType.Time => DatabaseType.Time,
                SqlLiteralType.Timestamp => DatabaseType.DateTime, SqlLiteralType.TimestampWithTimeZone => DatabaseType.DateTimeOffset,
                SqlLiteralType.Interval => DatabaseType.TimeSpan, SqlLiteralType.Binary => DatabaseType.Binary, _ => null,
            };
            if (literalType is { } declared && declared != type.Storage.Type)
            {
                throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ResolveDefaultLiteralSqlPlanning, columnName, typed.LiteralType, type.Storage.Type), typed.Location);
            }
        }
        if (!SqlPersistedExpression.IsDefaultLiteral(expression))
        {
            var scope = new SqlExpressionEvaluator([], null, defaultCollation: _catalog.DefaultCollation, functions: _functions, cancellationToken: _cancellationToken);
            ValidateDefaultSyntax(expression, columnName);
            try
            {
                SqlPersistedExpression.Bind(expression, scope, declaring: true);
                ValidateExpression(expression, scope);
            }
            catch (SqlPlanningException failure)
            {
                throw new SqlPlanningException(failure.Diagnostics[0].Code!, string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.DefaultExpressionFailure, columnName, failure.Message), expression.Location, failure);
            }
            catch (SqlEvaluationException failure)
            {
                throw failure.WithContext(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DefaultExpressionFailure, columnName, "DEFAULT"));
            }
            catch (SqlExecutionException failure)
            {
                throw new SqlExecutionException(failure.Diagnostics[0].Code!, string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.DefaultExpressionFailure, columnName, failure.Message), failure, expression.Location);
            }
            ValidateDefaultType(expression, scope, type.Storage.Type, columnName);
        }
        return SqlPersistedExpression.Canonicalize(expression, $"DEFAULT of column '{columnName}' on table '{table}'");
    }

    // PostgreSQL heap.c:3409 admits defaults with the same assignment coercion as INSERT.
    internal static void ValidateDefaultType(SqlExpression expression, SqlExpressionEvaluator scope, DatabaseType target, string column,
        bool assignmentCast = false)
    {
        var source = scope.StaticTypeOf(expression);
        if (!assignmentCast && !CanAssignInsertType(source, target) && !(source == DatabaseType.DateTimeOffset && target == DatabaseType.DateTime))
        {
            throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.DefaultTypeIncompatible, column, source, target), expression.Location);
        }
    }

    private void ValidateDefaultSyntax(SqlExpression expression, string column)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlColumnReferenceExpression or SqlParameterExpression or SqlSubqueryExpression or SqlExistsExpression or SqlQuantifiedComparisonExpression or SqlStarExpression or SqlQualifiedStarExpression ||
            expression is SqlFunctionCallExpression call && _functions.Catalog.IsAggregate(call.FunctionName))
        {
            throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.DefaultVariablesForbidden, column), expression.Location);
        }
        foreach (var child in Children(expression)) { ValidateDefaultSyntax(child, column); }
    }

    private IReadOnlyList<string> DefaultCalls(string? text)
    {
        if (text is null) { return []; }
        var expression = SqlPersistedExpression.Load(text, "DEFAULT");
        if (SqlSequenceDefault.IsCandidate(expression))
        {
            var sequence = SqlSequenceDefault.Resolve(_catalog, expression);
            (SequenceUsage ??= new()).Names.Add(sequence.ObjectId);
            return [SqlSequenceDefault.Dependency(sequence.ObjectId)];
        }
        var scope = new SqlExpressionEvaluator([], null, defaultCollation: _catalog.DefaultCollation, functions: _functions, cancellationToken: _cancellationToken);
        return SqlDefinitionBinder.FunctionCalls(expression, scope);
    }

    /// <summary>Validates the column override without changing inherited database defaults.</summary>
    private static Collation? ResolveColumnCollation(SqlColumnDefinition definition, DatabaseTypeInfo type)
    {
        if (definition.CollationName is null)
        {
            return null;
        }
        if ((type.ElementType ?? type).Type is not (DatabaseType.String or DatabaseType.Character))
        {
            throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ResolveColumnCollationSqlPlanning, definition.ColumnName, type.Type));
        }
        try { return Collation.FromName(definition.CollationName); }
        catch (DatabaseTypeException failure)
        {
            string message = definition.DefaultValue is null ? failure.Message : string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.DefaultExpressionFailure, definition.ColumnName, failure.Message);
            throw new SqlExecutionException(SqlExecutionException.UndefinedObjectCode, message, failure);
        }
    }

    private SqlDropTablePlan PlanDropTable(SqlDropTableExpression drop)
    {
        string schema = drop.Table.SchemaName ?? DefaultSchema;
        if (!drop.IfExists) { SqlNamespaces.Require(_catalog, schema); }
        return new(schema, drop.Table.TableName, drop.IfExists);
    }

    private SqlCreateIndexPlan PlanCreateIndex(SqlCreateIndexExpression create)
    {
        if (string.IsNullOrWhiteSpace(create.IndexName) || create.IndexName == "?")
        {
            throw new SqlPlanningException("CS05013", ErrorMessages.SqlPlannerPlanCreateIndexSqlPlanning, create.Location);
        }

        if (create.Columns.Count == 0)
        {
            throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlPlannerPlanCreateIndexSqlPlanning2, create.IndexName), create.Location);
        }

        SqlNamespaces.Require(_catalog, create.Table.SchemaName ?? DefaultSchema);
        var table = ResolveTable(create.Table);

        var analyzer = create.FullTextConfig is null ? null : SqlTextSearch.Describe(create.FullTextConfig);
        if (analyzer is not null && (create.Columns.Count > 32 || create.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != create.Columns.Count))
        { throw new SqlPlanningException("CS05103", ErrorMessages.TextIndexColumns, create.Location); }
        foreach (string column in create.Columns)
        {
            int ordinal = FindColumnOrdinal(table, column);
            if (analyzer is not null)
            {
                RequireStoredKey(table.Columns[ordinal]);
                if (table.Columns[ordinal].Enum is not null || table.Columns[ordinal].Type.Type is not (DatabaseType.String or DatabaseType.Character))
                { throw new SqlPlanningException("CS05103", ErrorMessages.TextIndexColumns, create.Location); }
                continue;
            }
            RequireStoredKey(table.Columns[ordinal]);
            if ((table.Columns[ordinal].Type.ElementType ?? table.Columns[ordinal].Type).Type is DatabaseType.String or DatabaseType.Character or DatabaseType.Json
                && !(table.Columns[ordinal].Collation ?? _catalog.DefaultCollation).IsIndexBacked)
            {
                throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConstraintCollationUnsupported, column), create.Location);
            }
        }

        string[] included = Array.Empty<string>();
        if (create.IncludedColumns.Count != 0)
        {
            SqlCatalogIndex.ValidateIncludedColumns(create.Columns, create.IncludedColumns, isPrimaryKey: false);
            included = new string[create.IncludedColumns.Count];
            for (int i = 0; i < included.Length; i++)
            {
                var column = table.Columns[FindColumnOrdinal(table, create.IncludedColumns[i])];
                RequireStoredKey(column);
                included[i] = column.Name;
            }
        }

        var partial = create.Predicate is null ? null : SqlPartialIndexPredicate.Declare(table, create, _catalog.DefaultCollation, _functions);
        return new SqlCreateIndexPlan(table, create.IndexName, create.Columns, create.IsUnique, create.IfNotExists, create.KeyOrders.Select(order => (SqlCatalogIndexKeyOrder)order).ToArray(), included, partial, analyzer);
    }

    private SqlDropIndexPlan PlanDropIndex(SqlDropIndexExpression drop)
    {
        if (string.IsNullOrWhiteSpace(drop.IndexName) || drop.IndexName == "?")
        {
            throw new SqlPlanningException("CS05013", ErrorMessages.SqlPlannerPlanDropIndexSqlPlanning, drop.Location);
        }

        if (drop.Table.TableName == "?")
        {
            throw new SqlPlanningException("CS05013", ErrorMessages.SqlPlannerPlanDropIndexSqlPlanning2, drop.Location);
        }

        SqlNamespaces.Require(_catalog, drop.Table.SchemaName ?? DefaultSchema);
        return new SqlDropIndexPlan(ResolveTable(drop.Table), drop.IndexName, drop.IfExists);
    }

    private SqlPlan PlanAlterTable(SqlAlterTableExpression alter)
    {
        string schema = alter.Table.SchemaName ?? DefaultSchema;
        SqlNamespaces.Require(_catalog, schema);

        return alter.Action switch
        {
            SqlAlterAddColumnAction add => PlanAddColumn(schema, alter.Table.TableName, add),
            SqlAlterDropColumnAction drop => new SqlDropColumnPlan(schema, alter.Table.TableName, drop.ColumnName),
            SqlAlterAddConstraintAction add => new SqlAddConstraintPlan(ResolveTable(alter.Table), add.Constraint),
            SqlAlterDropConstraintAction drop => new SqlDropConstraintPlan(ResolveTable(alter.Table), drop.ConstraintName),
            SqlAlterDropExpressionAction change => PlanDropExpression(alter.Table, change),
            SqlAlterIdentityAction change => new SqlAlterIdentityPlan(ResolveTable(alter.Table), change),
            SqlAlterColumnAction change => PlanAlterColumn(alter.Table, change),
            SqlAlterColumnTypeAction change => PlanAlterColumnType(alter.Table, change),
            SqlAlterRenameTableAction rename => new SqlRenamePlan(ResolveTable(alter.Table), null, rename.NewName),
            SqlAlterRenameColumnAction rename => new SqlRenamePlan(ResolveTable(alter.Table), rename.ColumnName, rename.NewName),
            SqlAlterSetDefaultAction change => PlanColumnFacet(alter.Table, change.ColumnName, change.DefaultValue, false, null),
            SqlAlterDropDefaultAction change => PlanColumnFacet(alter.Table, change.ColumnName, null, true, null),
            SqlAlterSetNotNullAction change => PlanColumnFacet(alter.Table, change.ColumnName, null, false, false),
            SqlAlterDropNotNullAction change => PlanColumnFacet(alter.Table, change.ColumnName, null, false, true),
            _ => throw new SqlPlanningException("CS05013", ErrorMessages.SqlPlannerPlanAlterTableSqlPlanning, alter.Location),
        };
    }

    private SqlAlterColumnPlan PlanColumnFacet(SqlTableReference reference, string name, SqlExpression? value, bool dropDefault, bool? nullable)
    {
        var table = ResolveTable(reference);
        var previous = table.Columns[FindColumnOrdinal(table, name)];
        if (previous.Generation is not null && (value is not null || dropDefault)) { throw GeneratedAlter(name); }
        if (previous.Identity is not null && (value is not null || dropDefault || nullable == true))
        {
            throw SqlPlanningException.IdentityViolation(name, ErrorMessages.IdentityAlterForbidden);
        }
        if (nullable == true && table.PrimaryKeyColumns.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            throw new SqlPlanningException("CS00003", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ColumnNullabilityConflict, name));
        }
        var type = SqlType.ForStorage(previous.Type);
        if ((value is not null || dropDefault) && previous.DomainName is { } domainName)
        {
            if (!_functions.Types.TryGetDomain(domainName, out var domain))
            {
                throw SqlEvaluationException.UnknownType(domainName, $"Column '{name}'");
            }
            type = domain;
        }
        // Removing the column override re-inherits the domain default (rewriteHandler.c:1311).
        // A NULL override remains explicit when it hides a domain default (heap.c:2466-2475).
        string? text = value is not null
            ? ResolveDefaultLiteral(value, type, name, $"{table.Schema}.{table.Name}")
            : dropDefault ? type.DefaultLiteral : previous.DefaultLiteral;
        return new SqlAlterColumnPlan(table, new SqlCatalogColumn(previous.Name, previous.Type, nullable ?? previous.IsNullable,
            text, previous.Collation, previous.DomainName, value is not null ? DefaultCalls(text) : dropDefault ? [] : previous.DefaultFunctionCalls,
            previous.Identity, previous.MissingValueLiteral)
            { RecastDefault = value is null && !dropDefault && previous.RecastDefault, Generation = previous.Generation }, AllowDefaultChange: value is not null || dropDefault);
    }

    private SqlAlterColumnPlan PlanAlterColumn(SqlTableReference reference, SqlAlterColumnAction change)
    {
        var table = ResolveTable(reference);
        if (change.Column.Constraints.Count != 0 || change.Column.IsPrimaryKey)
        {
            throw new SqlPlanningException("CS05013", ErrorMessages.SqlPlannerPlanAlterColumnSqlPlanning);
        }
        var previous = table.Columns[FindColumnOrdinal(table, change.Column.ColumnName)];
        if (change.Column.GenerationExpression is not null || previous.Generation is not null) { throw GeneratedAlter(previous.Name); }
        if (change.Column.Identity is not null || previous.Identity is not null &&
            (change.Column.IsNullable || change.Column.DefaultValue is not null))
        {
            throw SqlPlanningException.IdentityViolation(change.Column.ColumnName, ErrorMessages.IdentityAlterForbidden);
        }
        if (change.Column.IsNullable && table.PrimaryKeyColumns.Contains(change.Column.ColumnName, StringComparer.OrdinalIgnoreCase))
        {
            throw new SqlPlanningException("CS00003", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ColumnNullabilityConflict, change.Column.ColumnName));
        }
        var type = ResolveColumnType(change.Column);
        if (previous.Identity is not null && previous.Type.Type != type.Storage.Type)
        {
            // The existing full-definition identity contract remains validation-only;
            // explicit TYPE selects identity conversion through the rewrite path.
            throw SqlPlanningException.IdentityViolation(change.Column.ColumnName, ErrorMessages.IdentityTypeChangeForbidden);
        }
        string? defaultText = ResolveDefaultLiteral(change.Column, $"{table.Schema}.{table.Name}");
        var collation = ResolveColumnCollation(change.Column, type.Storage);
        // Full definitions retain decision 49a's explicit facet contract even when
        // the type requires a rewrite. SET/DROP DEFAULT owns default changes.
        if (!string.Equals(previous.DefaultLiteral, defaultText, StringComparison.Ordinal))
        {
            throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ExecuteAlterColumnAsyncSqlPlanning, previous.Name));
        }
        if (change.Column.CollationName is null &&
            (previous.Collation ?? _catalog.DefaultCollation).Id != (collation ?? _catalog.DefaultCollation).Id)
        {
            throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.AlterColumnImplicitCollation, previous.Name));
        }
        var column = new SqlCatalogColumn(change.Column.ColumnName, type.Storage,
            change.Column.IsNullable, defaultText,
            collation, type.IsDomain ? type.Name : null,
            DefaultCalls(defaultText), previous.Identity, previous.MissingValueLiteral) { RecastDefault = previous.RecastDefault, Enum = previous.Enum };
        return RequiresColumnRewrite(previous, column)
            ? PlanColumnRewrite(table, column, type, null, reference, recastDefault: false)
            : new SqlAlterColumnPlan(table, column);
    }

    private SqlAddColumnPlan PlanAddColumn(string schema, string table, SqlAlterAddColumnAction add)
    {
        var type = ResolveColumnType(add.Column);
        if (!_catalog.TryGetTable(schema, table, out var current))
        {
            throw new SqlPlanningException("CS01014", string.Format(CultureInfo.CurrentCulture, ErrorMessages.TableMissing, schema, table));
        }
        var identity = ResolveIdentity(add.Column, type.Storage, current.Columns.Any(column => column.Identity is not null));
        if (identity is not null) { SequenceUsage ??= new(); }
        string? defaultLiteral = identity is null && add.Column.GenerationExpression is null
            ? ResolveDefaultLiteral(add.Column, $"{schema}.{table}") : null;
        var column = new SqlCatalogColumn(add.Column.ColumnName, type.Storage,
            add.Column.IsNullable && !add.Column.IsPrimaryKey && identity is null, defaultLiteral,
            ResolveColumnCollation(add.Column, type.Storage), type.IsDomain ? type.Name : null, DefaultCalls(defaultLiteral), identity) { Enum = type.Enum };
        if (add.Column.GenerationExpression is { } expression)
        {
            var provisional = new SqlCatalogTable(current.ObjectId, schema, table, [.. current.Columns, column]);
            column = PlanGeneration(provisional, current.Columns.Count, expression, add.Column.IsVirtual);
        }
        return new SqlAddColumnPlan(schema, table, column, add.Column.Constraints);
    }

    private SqlCatalogTable ResolveTable(SqlTableReference reference)
    {
        string schema = reference.SchemaName ?? DefaultSchema;

        if (!HasReadNamespace(schema) || !TryReadTable(schema, reference.TableName, out var table))
        {
            throw new SqlPlanningException("CS01014", string.Format(CultureInfo.CurrentCulture, ErrorMessages.TableMissing, schema, reference.TableName));
        }

        return table;
    }

    private static int FindColumnOrdinal(SqlCatalogTable table, string columnName)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (string.Equals(table.Columns[i].Name, columnName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new SqlPlanningException("CS01015", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ColumnNameMissing, table.Schema, table.Name, columnName));
    }

    /// <summary>
    /// Resolves a DDL type token like <c>VARCHAR(100)</c>, <c>DECIMAL(18, 4)</c> or <c>email</c>: a
    /// built-in type name of the declared dialect first, then a domain of the engine's type catalog
    /// (phase E3), whose column stores its base type.
    /// </summary>
    /// <exception cref="DatabaseException">The arguments are malformed, or a domain is given arguments.</exception>
    /// <exception cref="SqlEvaluationException">The name is neither a built-in type nor a registered domain (<c>CS02010</c>).</exception>
    private SqlType ResolveColumnType(SqlColumnDefinition column)
    {
        if (column.ResolvedType is { } builtIn) { return SqlType.ForStorage(builtIn); }
        string dataType = column.DataType;
        string columnName = column.ColumnName;
        // The parser normalizes the arguments; the catalog guards the planner seam so a malformed
        // argument is a statement error, never a raw FormatException that ends a wire session.
        if (_functions.Types.Resolve(dataType, out string? error) is { } type)
        {
            return type;
        }

        if (error is not null)
        {
            throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.PlannerResolveColumnTypeSqlPlanning, columnName, error));
        }

        throw SqlEvaluationException.UnknownType(dataType, $"Column '{columnName}'");
    }

    /// <summary>
    /// Resolves a CAST's target: the built-in type the parser resolved, with its length, precision
    /// and scale, or a domain of the engine's type catalog (phase E3), which the parser leaves to the
    /// planner.
    /// </summary>
    /// <param name="cast">The CAST.</param>
    /// <param name="types">The engine's type catalog.</param>
    /// <returns>The target type.</returns>
    /// <exception cref="DatabaseException">A domain is given type arguments.</exception>
    /// <exception cref="SqlEvaluationException">The name is neither a built-in type nor a registered domain (<c>CS02010</c>).</exception>
    internal static SqlType ResolveCastTarget(SqlCastExpression cast, SqlTypeCatalog types)
    {
        if (cast.TargetType.Equals("TSVECTOR", StringComparison.OrdinalIgnoreCase)) { return SqlType.TsVector; }
        if (cast.TargetType.Equals("TSQUERY", StringComparison.OrdinalIgnoreCase)) { return SqlType.TsQuery; }
        if (cast.TargetType.Equals("REGCLASS", StringComparison.OrdinalIgnoreCase)) { return SqlType.BigInt; }
        if (cast.TargetTypeInfo is { } builtIn)
        {
            return SqlType.ForStorage(builtIn);
        }

        if (types.Resolve(cast.TargetType, out string? error) is { } type)
        {
            return type;
        }

        if (error is not null)
        {
            throw new SqlPlanningException("CS02018", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.PlannerResolveCastTargetSqlPlanning, cast.TargetType, error), cast.Location);
        }

        throw SqlEvaluationException.UnknownType(cast.TargetType, "CAST target");
    }

    private static string LimitClause(SqlQueryBodyExpression select) => select.LimitSyntaxKind switch
    {
        SqlLimitSyntaxKind.Fetch => "FETCH",
        SqlLimitSyntaxKind.Top => "TOP",
        _ => "LIMIT",
    };

    private SqlRowCount? BindCount(SqlExpression? expression, string clause)
    {
        if (expression is null) { return null; }
        ValidateScopelessExpression(expression, clause);
        var bound = ScopelessEvaluator.Bind(expression);
        if (_commonTableState?.BindingUnused == true &&
            GroupExpressionType(expression, [], ScopelessEvaluator) is not (DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64))
        { throw new SqlPlanningException("CS02018", string.Format(CultureInfo.CurrentCulture, ErrorMessages.CountNonNegative, clause), expression.Location); }
        // nodeLimit.c:348 evaluates counts at executor startup/rescan, never in a cached plan.
        return new SqlRowCount(bound, clause, expression.Location);
    }

    /// <summary>
    /// Checks an expression the planner is about to bind.
    /// </summary>
    /// <param name="expression">The expression to validate.</param>
    /// <param name="evaluator">The evaluator resolving column references.</param>
    /// <param name="boundSubqueries">
    /// Subquery nodes this statement has already bound to child plans. A subquery outside
    /// that set has no child plan to execute. A null dictionary rejects every subquery.
    /// </param>
    /// <param name="boundValues">ORDER BY nodes already bound to output values.</param>
    /// <exception cref="DatabaseException">The expression cannot be planned.</exception>
    internal static void ValidateExpression(SqlExpression expression, SqlExpressionEvaluator evaluator,
        IReadOnlyDictionary<SqlExpression, DatabaseType>? boundSubqueries = null,
        IReadOnlyDictionary<SqlExpression, int>? boundValues = null, bool validateBooleanPositions = true)
    {
        try
        {
            ValidateExpressionCore(expression, evaluator, boundSubqueries, boundValues, validateBooleanPositions);
        }
        catch (SqlEvaluationException exception) when (exception.Diagnostics[0].Start is null && expression.Location is not null)
        {
            throw exception.At(expression.Location);
        }
    }

    // PostgreSQL parse_coerce.c:1163-1184 checks each Boolean construct by name and
    // reports datatype mismatch before execution. NULL remains an unknown predicate.
    private static void ValidatePredicate(SqlExpression expression, SqlExpressionEvaluator evaluator, string clause,
        IReadOnlyDictionary<SqlExpression, DatabaseType>? boundSubqueries = null)
    {
        ValidateExpression(expression, evaluator, boundSubqueries);
        ValidateBooleanOperand(expression, evaluator, clause, boundSubqueries, null);
    }

    private static void ValidateBooleanOperand(SqlExpression expression, SqlExpressionEvaluator evaluator, string clause,
        IReadOnlyDictionary<SqlExpression, DatabaseType>? boundSubqueries,
        IReadOnlyDictionary<SqlExpression, int>? boundValues, SqlExpression? diagnosticExpression = null)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        // ORDER BY aliases acquire their types in the completed output scope.
        if (boundValues is not null && ContainsBoundOutput(expression, boundValues)) { return; }
        // CASE/COALESCE resolve their own common result before Boolean admission.
        // An all-unknown result is TEXT, even when its literals spell TRUE/FALSE.
        if (SqlExpressionEvaluator.TryBooleanLiteral(expression, out _)) { return; }
        if (expression is SqlParameterExpression parameter &&
            evaluator.TryGetParameterValue(parameter, out var value) && value is not null && value is not bool)
        {
            throw SqlEvaluationException.BooleanRequired(clause, SqlExpressionEvaluator.OperandTypeName(value)).At((diagnosticExpression ?? expression).Location);
        }
        var type = evaluator.HasOutputValues ? evaluator.StaticTypeOf(expression)
            : StaticOperandType(expression, evaluator, boundSubqueries, boundValues) ?? evaluator.StaticTypeOf(expression);
        if (type is not (DatabaseType.Boolean or DatabaseType.Null))
        {
            // Resolve an invalid && signature before reporting that a valid
            // query conjunction cannot serve as a Boolean predicate.
            if (expression is SqlBinaryExpression { Operator: SqlBinaryOperator.DoubleAmpersand })
            { _ = evaluator.Bind(expression); }
            throw SqlEvaluationException.BooleanRequired(clause, SqlType.NameOf(type)).At((diagnosticExpression ?? expression).Location);
        }
    }

    private static void ValidateExpressionCore(SqlExpression expression, SqlExpressionEvaluator evaluator,
        IReadOnlyDictionary<SqlExpression, DatabaseType>? boundSubqueries,
        IReadOnlyDictionary<SqlExpression, int>? boundValues, bool validateBooleanPositions)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (boundValues is not null && boundValues.ContainsKey(expression))
        {
            return;
        }
        if (expression is SqlFunctionCallExpression mergeCall && IsMergeAction(mergeCall))
        {
            if (evaluator.IsBoundValue(expression)) { return; }
            throw new SqlPlanningException("CS01053", ErrorMessages.MergeActionContext, expression.Location);
        }
        if (expression is SqlFunctionCallExpression grouping && IsGrouping(grouping))
        {
            if (evaluator.IsBoundValue(expression) || evaluator.OuterGrouping(grouping) is not null) { return; }
            throw new SqlPlanningException("CS05074", ErrorMessages.GroupingPlacement, expression.Location);
        }
        bool isBound = boundSubqueries is not null && boundSubqueries.ContainsKey(expression);
        if (expression is SqlFunctionCallExpression { Filter: not null } filtered &&
            !evaluator.Functions.Catalog.IsAggregate(filtered.FunctionName))
        {
            throw new SqlPlanningException("CS05072", ErrorMessages.FilterRequiresAggregate, filtered.Location);
        }
        switch (expression)
        {
            case SqlParameterExpression parameter when !evaluator.TryGetParameterValue(parameter, out _):
                throw new SqlPlanningException("CS01020", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorMissingParameterSqlPlanning, parameter.ParameterName[1..]), parameter.Location);
            case SqlCollateExpression collate:
                try { Collation.FromName(collate.CollationName); }
                catch (DatabaseTypeException failure)
                { throw new SqlExecutionException(SqlExecutionException.UndefinedObjectCode, failure.Message, failure, collate.Location); }
                break;
            case SqlCastExpression cast:
                ValidateCast(cast, evaluator, boundSubqueries, boundValues);
                break;
            case SqlSubqueryExpression or SqlExistsExpression or SqlQuantifiedComparisonExpression when !isBound:
                throw new SqlPlanningException("CK00001", ErrorMessages.ValidateExpressionCoreSqlPlanning, expression.Location);
            case SqlColumnReferenceExpression reference:
                evaluator.ResolveColumn(reference); // resolves innermost first, then enclosing query scopes
                break;
            case SqlInExpression { Values: null } when !isBound:
                throw new SqlPlanningException("CK00001", ErrorMessages.ValidateExpressionCoreSqlPlanning2, expression.Location);
            case SqlUnaryExpression { Operator: SqlUnaryOperator.Negate or SqlUnaryOperator.Plus } sign
                when StaticOperandType(sign.Operand, evaluator, boundSubqueries, boundValues) is { } type && !IsNumeric(type) && !(sign.Operator == SqlUnaryOperator.Negate && type == DatabaseType.TimeSpan):
                // A sign over a value the plan already knows is not a number fails here, the same
                // over an empty table as over a populated one; the evaluator raises the same code
                // for an operand only a row's value reveals.
                throw SqlEvaluationException.InvalidOperandType(
                    sign.Operator == SqlUnaryOperator.Plus ? "+" : "-", type.ToString());
            case SqlUnaryExpression { Operator: SqlUnaryOperator.Negate or SqlUnaryOperator.Plus, Operand: SqlParameterExpression parameter } sign
                when evaluator.TryGetParameterValue(parameter, out object? value) && value is not null &&
                    !SqlExpressionEvaluator.IsSignOperand(sign.Operator, value):
                // A parameter's value is known before any row is read, so its type is checked here
                // too: the statement fails whether or not the table has rows.
                throw SqlEvaluationException.InvalidOperandType(
                    sign.Operator == SqlUnaryOperator.Plus ? "+" : "-", SqlExpressionEvaluator.OperandTypeName(value));
        }

        // A bound subquery is its own scope, already planned and validated on its own terms.
        if (isBound && expression is SqlSubqueryExpression or SqlExistsExpression)
        {
            return;
        }

        foreach (var child in Children(expression))
        {
            ValidateExpression(child, evaluator, boundSubqueries, boundValues, validateBooleanPositions);
        }

        if (validateBooleanPositions) { ValidateBooleanPositions(expression, evaluator, boundSubqueries, boundValues); }

        if (expression is SqlBinaryExpression { Operator: SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo } arithmetic)
        {
            ValidateTemporalArithmetic(arithmetic, evaluator);
        }

        // After its arguments, as PostgreSQL resolves a call, so an argument's error is reported
        // first. The planner's walk (ValidateFunctionCalls) checked every call's count already; this
        // chooses the overload by the arguments' types, with the scope's columns in hand.
        if (expression is SqlFunctionCallExpression call &&
            (boundValues is null || !ContainsBoundOutput(call, boundValues)))
        {
            ResolveCall(call, evaluator);
        }
        // Calls using output aliases resolve when BindOrdering supplies the completed
        // projection's types. The input scope cannot choose their overloads yet.
    }

    private static void ValidateBooleanPositions(SqlExpression expression, SqlExpressionEvaluator evaluator,
        IReadOnlyDictionary<SqlExpression, DatabaseType>? boundSubqueries,
        IReadOnlyDictionary<SqlExpression, int>? boundValues)
    {
        switch (expression)
        {
            case SqlLogicalExpression logical:
                foreach (var operand in logical.Operands)
                {
                    ValidateBooleanOperand(operand, evaluator, logical.Operator == SqlLogicalOperator.And ? "AND" : "OR", boundSubqueries, boundValues);
                }
                break;
            case SqlBinaryExpression { Operator: SqlBinaryOperator.And or SqlBinaryOperator.Or } binary:
                ValidateBooleanOperand(binary.Left, evaluator, binary.Operator == SqlBinaryOperator.And ? "AND" : "OR", boundSubqueries, boundValues);
                ValidateBooleanOperand(binary.Right, evaluator, binary.Operator == SqlBinaryOperator.And ? "AND" : "OR", boundSubqueries, boundValues);
                break;
            case SqlUnaryExpression { Operator: SqlUnaryOperator.Not } unary:
                // Preserve NOT's established operator span, including LIMIT/OFFSET diagnostics.
                ValidateBooleanOperand(unary.Operand, evaluator, "NOT", boundSubqueries, boundValues, unary);
                break;
            case SqlBooleanTestExpression test:
                ValidateBooleanOperand(test.Operand, evaluator, $"IS {test.TruthValue.ToString().ToUpperInvariant()}", boundSubqueries, boundValues, test);
                break;
            case SqlCaseExpression { Input: null } conditional:
                foreach (var when in conditional.WhenClauses)
                {
                    ValidateBooleanOperand(when.Condition, evaluator, "CASE WHEN", boundSubqueries, boundValues);
                }
                break;
        }
    }

    private static bool ContainsBoundOutput(SqlExpression expression, IReadOnlyDictionary<SqlExpression, int> outputs)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (outputs.ContainsKey(expression)) { return true; }
        foreach (var child in Children(expression))
        { if (ContainsBoundOutput(child, outputs)) { return true; } }
        return false;
    }

    internal static void ValidateTemporalArithmetic(SqlBinaryExpression arithmetic, SqlExpressionEvaluator evaluator)
        => ValidateTemporalOperands(arithmetic, arithmetic.Left, arithmetic.Right, evaluator);

    // Check the possible values of alternatives even where projection common-type inference
    // does not run (WHERE, UPDATE and CHECK). Ordinary numeric operands allocate no walk state.
    private static void ValidateTemporalOperands(SqlBinaryExpression arithmetic, SqlExpression leftExpression,
        SqlExpression rightExpression, SqlExpressionEvaluator evaluator)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (ValidateAlternatives(leftExpression, rightExpression, left: true) ||
            ValidateAlternatives(rightExpression, leftExpression, left: false)) { return; }
        var left = evaluator.StaticTypeOf(leftExpression);
        var right = evaluator.StaticTypeOf(rightExpression);
        if ((SqlTemporalArithmetic.IsTemporal(left) || SqlTemporalArithmetic.IsTemporal(right)) &&
            left != DatabaseType.Null && right != DatabaseType.Null &&
            SqlTemporalArithmetic.ResultType(arithmetic.Operator, left, right) == DatabaseType.Null)
        { throw SqlTemporalArithmetic.InvalidOperands(arithmetic.Operator, left, right, arithmetic.Location); }

        bool ValidateAlternatives(SqlExpression expression, SqlExpression other, bool left)
        {
            switch (expression)
            {
                case SqlFunctionCallExpression call when SqlStandardLibrary.IsCommonTypeForm(call.FunctionName):
                    foreach (var argument in call.Arguments) { ValidatePair(argument); }
                    return true;
                case SqlFunctionCallExpression call when call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase):
                    ValidatePair(call.Arguments[0]);
                    return true;
                case SqlCaseExpression conditional:
                    foreach (var clause in conditional.WhenClauses) { ValidatePair(clause.Result); }
                    if (conditional.ElseResult is not null) { ValidatePair(conditional.ElseResult); }
                    return true;
                case SqlCollateExpression collate:
                    ValidatePair(collate.Operand);
                    return true;
                default:
                    return false;
            }

            void ValidatePair(SqlExpression alternative)
                => ValidateTemporalOperands(arithmetic, left ? alternative : other, left ? other : alternative, evaluator);
        }
    }

    /// <summary>
    /// Checks a <c>CAST</c> while planning, the same over an empty table as over a populated one: its
    /// target resolves (a name the parser does not know is a domain of the engine's type catalog, or
    /// <c>CS02010</c>), and when the plan knows the operand's type, a registered cast converts it
    /// to the target, or the operand has the target's storage type already (<c>CS02011</c>
    /// otherwise, PostgreSQL's "cannot cast type ... to ..." at parse analysis). An operand whose
    /// type only its value reveals, a parameter or NULL, is checked when it is evaluated.
    /// </summary>
    /// <param name="cast">The CAST.</param>
    /// <param name="evaluator">The scope its operand is typed in.</param>
    /// <param name="boundSubqueries">The subqueries the statement bound, with their types.</param>
    /// <param name="boundValues">ORDER BY nodes already bound to output values.</param>
    /// <exception cref="SqlEvaluationException">The target does not resolve, or no cast converts the operand.</exception>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ValidateCast(SqlCastExpression cast, SqlExpressionEvaluator evaluator,
        IReadOnlyDictionary<SqlExpression, DatabaseType>? boundSubqueries, IReadOnlyDictionary<SqlExpression, int>? boundValues)
    {
        if (cast.TargetType.Equals("REGCLASS", StringComparison.OrdinalIgnoreCase)) { return; }
        var types = evaluator.Functions.Types;
        var target = ResolveCastTarget(cast, types);
        // Reuse the binder's CASE, arithmetic and aggregate result inference, while an
        // expression whose result type depends on a parameter still checks at evaluation.
        // PostgreSQL parse_expr.c:2764-2788 validates the transformed operand's type here.
        if (CastTypeDependsOnParameter(cast.Operand, evaluator)) { return; }
        var declared = StaticOperandType(cast.Operand, evaluator, boundSubqueries, boundValues)
            ?? evaluator.StaticTypeOf(cast.Operand);
        if (declared == DatabaseType.Null)
        {
            return;
        }

        var source = declared;
        if (source == DatabaseType.Array && target.Storage.ElementType is { } destination &&
            cast.Operand is not SqlArrayExpression && evaluator.ElementOf(cast.Operand) is { } element &&
            element.Type != destination.Type && types.ResolveElementCast(element.Type, SqlType.ForStorage(destination)) is null)
        { throw SqlEvaluationException.CannotCast(SqlType.NameOf(element.Type) + "[]", target); }
        if (source == target.Storage.Type)
        {
            return;
        }

        if (source == DatabaseType.Array && target.Storage.Type is DatabaseType.String or DatabaseType.Character ||
            source is DatabaseType.String or DatabaseType.Character && target.Storage.Type == DatabaseType.Array) { return; }
        if (source == DatabaseType.Array || target.Storage.Type == DatabaseType.Array)
        {
            throw SqlEvaluationException.CannotCast(SqlType.NameOf(source), target);
        }
        var sourceDomain = evaluator.SourceDomain(cast.Operand);
        if (types.ResolveCast(sourceDomain, source, target) is null)
        {
            throw SqlEvaluationException.CannotCast(
                sourceDomain is not null && sourceDomain.Storage.Type == declared ? sourceDomain.Name : SqlType.NameOf(declared), target);
        }
    }

    private static bool CastTypeDependsOnParameter(SqlExpression expression, SqlExpressionEvaluator evaluator)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return expression switch
        {
            SqlParameterExpression => true,
            SqlCollateExpression collate => CastTypeDependsOnParameter(collate.Operand, evaluator),
            SqlUnaryExpression { Operator: SqlUnaryOperator.Plus or SqlUnaryOperator.Negate or SqlUnaryOperator.BitwiseNot } sign
                => CastTypeDependsOnParameter(sign.Operand, evaluator),
            SqlBinaryExpression { Operator: SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply
                or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo } arithmetic
                => CastTypeDependsOnParameter(arithmetic.Left, evaluator) || CastTypeDependsOnParameter(arithmetic.Right, evaluator),
            SqlBinaryExpression bitwise when SqlBitwise.IsBinary(bitwise.Operator)
                => CastTypeDependsOnParameter(bitwise.Left, evaluator) || CastTypeDependsOnParameter(bitwise.Right, evaluator),
            SqlCaseExpression conditional => conditional.WhenClauses.Any(clause => CastTypeDependsOnParameter(clause.Result, evaluator))
                || conditional.ElseResult is not null && CastTypeDependsOnParameter(conditional.ElseResult, evaluator),
            SqlFunctionCallExpression call when evaluator.CallResultDependsOnArguments(call)
                => call.Arguments.Any(argument => CastTypeDependsOnParameter(argument, evaluator)),
            _ => false,
        };
    }

    /// <summary>
    /// Resolves a call to its overload while planning: a call no overload's types accept fails here
    /// with <c>CS01006</c>, and one several accept equally well with <c>CS01008</c>, the same
    /// over an empty table as over a populated one.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="evaluator">The scope its arguments are typed in.</param>
    /// <exception cref="SqlEvaluationException">The call does not resolve to exactly one overload.</exception>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ResolveCall(SqlFunctionCallExpression call, SqlExpressionEvaluator evaluator)
    {
        if (SqlStandardLibrary.IsEvaluatorForm(call.FunctionName)) { evaluator.ValidateEvaluatorForm(call); }
        else { evaluator.ResolveFunction(call); }
    }

    /// <summary>
    /// The type a sign's or a CAST's operand has whatever row it is evaluated on, when the plan can
    /// tell: a literal (an integer literal is INTEGER when it fits, otherwise BIGINT, and a
    /// fractional one NUMERIC), a column, a COLLATE or CAST, a predicate, a concatenation, a scalar call's resolved
    /// result type, or a bound scalar subquery. Null for a parameter or NULL, an ORDER BY value
    /// bound to an output column, or computed shapes (arithmetic, aggregates and CASE) whose richer
    /// binder inference <see cref="ValidateCast"/> uses as a fallback. A sign over a parameter is
    /// checked against its supplied value instead by <see cref="ValidateExpression"/>.
    /// </summary>
    private static DatabaseType? StaticOperandType(SqlExpression expression, SqlExpressionEvaluator evaluator,
        IReadOnlyDictionary<SqlExpression, DatabaseType>? boundSubqueries, IReadOnlyDictionary<SqlExpression, int>? boundValues)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (boundValues is not null && boundValues.ContainsKey(expression))
        {
            return null;
        }

        return expression switch
        {
            SqlLiteralExpression { LiteralType: SqlLiteralType.String } => DatabaseType.String,
            SqlLiteralExpression { LiteralType: SqlLiteralType.Boolean } => DatabaseType.Boolean,
            SqlLiteralExpression { LiteralType: SqlLiteralType.Integer } literal => evaluator.StaticTypeOf(literal),
            SqlLiteralExpression { LiteralType: SqlLiteralType.Float } => DatabaseType.Decimal,
            SqlLiteralExpression { LiteralType: SqlLiteralType.Date } => DatabaseType.Date,
            SqlLiteralExpression { LiteralType: SqlLiteralType.Time } => DatabaseType.Time,
            SqlLiteralExpression { LiteralType: SqlLiteralType.Timestamp } => DatabaseType.DateTime,
            SqlLiteralExpression { LiteralType: SqlLiteralType.TimestampWithTimeZone } => DatabaseType.DateTimeOffset,
            SqlLiteralExpression { LiteralType: SqlLiteralType.Interval } => DatabaseType.TimeSpan,
            SqlLiteralExpression { LiteralType: SqlLiteralType.Binary } => DatabaseType.Binary,
            SqlColumnReferenceExpression column => evaluator.ResolveColumnType(column),
            SqlCollateExpression collate => StaticOperandType(collate.Operand, evaluator, boundSubqueries, boundValues),
            SqlCastExpression cast => cast.TargetTypeInfo?.Type ?? evaluator.TryResolveCastTarget(cast)?.Storage.Type,
            SqlUnaryExpression { Operator: SqlUnaryOperator.Not } => DatabaseType.Boolean,
            SqlLogicalExpression => DatabaseType.Boolean,
            SqlJsonFunctionExpression jsonFunction => evaluator.JsonReturning(jsonFunction).Storage.Type,
            SqlBinaryExpression json when SqlJsonAccess.IsOperator(json.Operator) => evaluator.StaticTypeOf(json),
            SqlBinaryExpression { Operator: SqlBinaryOperator.Concat or SqlBinaryOperator.DoubleAmpersand
                or SqlBinaryOperator.QueryPhrase } binary => evaluator.StaticTypeOf(binary),
            SqlArraySubscriptExpression subscript => evaluator.StaticTypeOf(subscript),
            SqlBinaryExpression bitwise when SqlBitwise.IsBinary(bitwise.Operator) => evaluator.StaticTypeOf(bitwise),
            SqlUnaryExpression { Operator: SqlUnaryOperator.BitwiseNot or SqlUnaryOperator.QueryNot } unary => evaluator.StaticTypeOf(unary),
            SqlBinaryExpression { Operator: not (SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply
                or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo) } => DatabaseType.Boolean,
            SqlDistinctExpression or SqlBooleanTestExpression or SqlIsJsonExpression or SqlIsNullExpression or SqlBetweenExpression or SqlInExpression or SqlQuantifiedComparisonExpression or SqlQuantifiedArrayComparisonExpression or SqlLikeExpression or SqlExistsExpression => DatabaseType.Boolean,
            SqlSubqueryExpression when boundSubqueries is not null && boundSubqueries.TryGetValue(expression, out var type) => type,
            // A scalar call's resolved result type: UPPER and LOWER take their argument's type, so
            // UPPER over text is text. CAST's binder fallback also types aggregate results.
            SqlFunctionCallExpression call => evaluator.StaticCallType(call, scalarOnly: true) is var result && result != DatabaseType.Null
                ? result
                : null,
            _ => null,
        };
    }

    private static bool IsNumeric(DatabaseType type) => type is DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32
        or DatabaseType.Int64 or DatabaseType.Float32 or DatabaseType.Float64 or DatabaseType.Decimal or DatabaseType.Null;

    /// <summary>Whether a projection or an ordering key of a SELECT calls an aggregate, which makes the SELECT a grouping.</summary>
    private bool ProjectsOrOrdersByAggregate(SqlSelectExpression select)
    {
        for (int i = 0; i < select.Windows.Count; i++)
        {
            var definition = select.Windows[i].Specification;
            for (int k = 0; k < definition.PartitionBy.Count; k++) { if (ContainsAggregate(definition.PartitionBy[k])) { return true; } }
            for (int k = 0; k < definition.OrderBy.Count; k++) { if (ContainsAggregate(definition.OrderBy[k].Expression)) { return true; } }
        }
        for (int index = 0; index < select.Columns.Count; index++)
        {
            if (ContainsAggregate(select.Columns[index].Expression))
            {
                return true;
            }
        }
        for (int i = 0; i < select.DistinctOn.Count; i++) { if (ContainsAggregate(select.DistinctOn[i])) { return true; } }
        for (int index = 0; index < select.OrderBy.Count; index++)
        {
            if (ContainsAggregate(select.OrderBy[index].Expression))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether an expression calls an aggregate of the engine's catalog, outside a subquery.</summary>
    /// <remarks>
    /// The children are walked by index where they are a list, as every operand list and a leaf's
    /// empty sequence are: an instance method passed as a predicate would allocate a delegate on
    /// every call, which an INSERT of parameters pays once per value.
    /// </remarks>
    private bool ContainsAggregate(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlFunctionCallExpression call && _functions.Catalog.IsAggregate(call.FunctionName))
        {
            return true;
        }

        var children = Children(expression);
        if (children is IReadOnlyList<SqlExpression> list)
        {
            for (int index = 0; index < list.Count; index++)
            {
                if (ContainsAggregate(list[index]))
                {
                    return true;
                }
            }

            return false;
        }

        foreach (var child in children)
        {
            if (ContainsAggregate(child))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds volatile or unresolved operations outside subqueries. For a seek bound, also
    /// keeps budgeted scalar operators in the residual, even inside an ordinary comparison operand.
    /// </summary>
    private bool RequiresRuntimeEvaluation(SqlExpression expression, bool indexBound = false)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlNextValueExpression || expression is SqlCastExpression { TargetType: "REGCLASS" }) { return true; }
        if (indexBound && (expression is SqlArraySubscriptExpression or SqlQuantifiedArrayComparisonExpression ||
            expression is SqlBinaryExpression binary && (SqlJsonbOperators.IsContainmentOrExistence(binary.Operator) ||
                binary.Operator == SqlBinaryOperator.DoubleAmpersand || binary.Operator == SqlBinaryOperator.Concat &&
                (MayBeArrayInput(binary.Left) || MayBeArrayInput(binary.Right)))))
        { return true; }
        if (expression is SqlFunctionCallExpression call && !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName))
        {
            try
            {
                var function = ScopelessEvaluator.ResolveFunction(call);
                if (function is not { Volatility: not SqlFunctionVolatility.Volatile } ||
                    indexBound && function is SqlArrayFunction or SqlExpressionFunction { MayUseArrayOrJsonbOperators: true })
                {
                    return true;
                }
            }
            catch (SqlEvaluationException)
            {
                return true; // it fails when evaluated; never a seek bound
            }
        }

        foreach (var child in Children(expression))
        {
            if (RequiresRuntimeEvaluation(child, indexBound))
            {
                return true;
            }
        }

        return false;

        bool MayBeArrayInput(SqlExpression operand) => MayUseArraySyntax(operand) || operand is SqlParameterExpression &&
            ScopelessEvaluator.StaticTypeOf(operand) == DatabaseType.Array;
    }

    /// <summary>Finds conversions even when wrapped in an unsupported DDL default expression.</summary>
    private static bool ContainsCast(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return expression is SqlCastExpression || Children(expression).Any(ContainsCast);
    }

    /// <summary>
    /// The operand nodes of an expression, in source order; a subquery's own query is opaque.
    /// </summary>
    /// <remarks>
    /// Every walker that recurses through these children calls
    /// <see cref="RuntimeHelpers.EnsureSufficientExecutionStack"/> before it descends (#1151). A
    /// parsed tree is at most the engine's configured expression nesting limit deep (256 levels
    /// by default, at most 4096), so the check fails for a statement within a high limit that the
    /// thread has too little stack for, or on a thread created with a small stack, and the
    /// statement then fails with <c>CS05004</c> instead of the process overflowing the stack.
    /// An <c>AND</c> or <c>OR</c> chain yields all of its terms at one level, so a walker iterates
    /// a chain of any length instead of recursing once per term. A new walker follows the same
    /// rule.
    /// <para>
    /// A node with no operands (a literal, parameter, column, <c>*</c> or subquery) returns the
    /// shared empty sequence, and a chain or a call its own operand list, so the walkers that visit
    /// every node of every statement allocate nothing for most of them.
    /// </para>
    /// </remarks>
    internal static IEnumerable<SqlExpression> Children(SqlExpression expression) => expression switch
    {
        SqlJsonFunctionExpression json => json.GetOperands(),
        SqlWindowExpression window => WindowChildren(window),
        SqlArrayExpression array => array.Elements,
        SqlGroupingSetExpression grouping => grouping.Items,
        SqlLogicalExpression logical => logical.Operands,
        SqlFunctionCallExpression { Filter: not null } function => FilterOperands(function),
        SqlFunctionCallExpression function => function.OrderBy.Count == 0 ? function.Arguments :
            function.Arguments.Concat(function.OrderBy.Select(key => key.Expression)),
        SqlCollateExpression or SqlBinaryExpression or SqlUnaryExpression or SqlDistinctExpression or SqlBooleanTestExpression or SqlIsJsonExpression or SqlIsNullExpression or SqlBetweenExpression
            or SqlInExpression or SqlQuantifiedComparisonExpression or SqlLikeExpression or SqlCaseExpression or SqlCastExpression => Operands(expression),
        SqlArraySubscriptExpression subscript => (subscript.LowerBound, subscript.UpperBound) switch
        {
            ({ } lower, { } upper) => new[] { subscript.Operand, lower, upper },
            ({ } lower, null) => new[] { subscript.Operand, lower },
            (null, { } upper) => new[] { subscript.Operand, upper },
            _ => new[] { subscript.Operand },
        },
        SqlQuantifiedArrayComparisonExpression quantified => new[] { quantified.Operand, quantified.Array },
        _ => [],
    };

    private static IEnumerable<SqlExpression> WindowChildren(SqlWindowExpression window)
    {
        foreach (var child in Children(window.Function)) { yield return child; }
        if (window.Specification is not { } specification) { yield break; }
        foreach (var key in specification.PartitionBy) { yield return key; }
        foreach (var key in specification.OrderBy) { yield return key.Expression; }
        if (specification.Frame?.Start.Offset is { } start) { yield return start; }
        if (specification.Frame?.End.Offset is { } end) { yield return end; }
    }

    private static IEnumerable<SqlExpression> FilterOperands(SqlFunctionCallExpression call)
    {
        foreach (var argument in call.Arguments) { yield return argument; }
        foreach (var key in call.OrderBy) { yield return key.Expression; }
        yield return call.Filter!;
    }

    /// <summary>The operands of a node that has some, in source order (<see cref="Children"/>).</summary>
    private static IEnumerable<SqlExpression> Operands(SqlExpression expression)
    {
        switch (expression)
        {
            case SqlCollateExpression collate:
                yield return collate.Operand;
                break;
            case SqlBinaryExpression binary:
                yield return binary.Left;
                yield return binary.Right;
                break;
            case SqlUnaryExpression unary:
                yield return unary.Operand;
                break;
            case SqlDistinctExpression distinct:
                yield return distinct.Left;
                yield return distinct.Right;
                break;
            case SqlBooleanTestExpression test:
                yield return test.Operand;
                break;
            case SqlIsJsonExpression json:
                yield return json.Operand;
                break;
            case SqlIsNullExpression isNull:
                yield return isNull.Operand;
                break;
            case SqlBetweenExpression between:
                yield return between.Operand;
                yield return between.Low;
                yield return between.High;
                break;
            case SqlQuantifiedComparisonExpression quantified:
                yield return quantified.Operand;
                break;
            case SqlInExpression inExpression:
                yield return inExpression.Operand;
                if (inExpression.Values is not null)
                {
                    foreach (var value in inExpression.Values)
                    {
                        yield return value;
                    }
                }
                break;
            case SqlLikeExpression like:
                yield return like.Operand;
                yield return like.Pattern;
                if (like.Escape is not null) { yield return like.Escape; }
                break;
            case SqlCaseExpression caseExpression:
                if (caseExpression.Input is not null)
                {
                    yield return caseExpression.Input;
                }
                foreach (var when in caseExpression.WhenClauses)
                {
                    yield return when.Condition;
                    yield return when.Result;
                }
                if (caseExpression.ElseResult is not null)
                {
                    yield return caseExpression.ElseResult;
                }
                break;
            case SqlCastExpression cast:
                yield return cast.Operand;
                break;
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanner value)
        {
            _ = value;
        }
    }
}
