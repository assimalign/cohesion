using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private int _subqueryDepth;
    // Use the existing optional query-scope reference: stored-only planning must not
    // grow its allocation footprint just because correlated queries are available.
    private SqlCorrelationScope? OuterScope
    {
        get => _queryScopes?.OuterScope;
        set => (_queryScopes ??= new()).OuterScope = value;
    }

    private HashSet<int>? OuterDependencies
    {
        get => _queryScopes?.OuterDependencies;
        set => (_queryScopes ??= new()).OuterDependencies = value;
    }

    private int NextCorrelationScope() => (_queryScopes ??= new()).NextScopeId++;

    /// <summary>
    /// The result type of every subquery bound while planning this statement, keyed by
    /// its source node. Grouping needs a key's type before any row exists, and a subquery
    /// node carries no type of its own.
    /// </summary>
    private readonly Dictionary<SqlExpression, DatabaseType> _subqueryTypes = new();

    /// <summary>
    /// The slot every subquery bound while planning this statement fills, keyed by its source node
    /// and numbered from zero across every nesting level: the expression binder turns each such node
    /// into a read of its slot (<see cref="SqlBoundSubquery"/>, <see cref="SqlBoundInSubquery"/>).
    /// </summary>
    private readonly Dictionary<SqlExpression, SqlSubquerySlot> _subquerySlots = new();

    /// <summary>The number of subquery slots this statement has numbered so far.</summary>
    private int _subquerySlotCount;

    /// <summary>
    /// Binds children through lexical scopes, then binds the ordinary relational operators over
    /// typed slots. The executor awaits correlated children; scalar evaluation never runs a query.
    /// </summary>
    private SqlPlan PlanSubqueries(SqlSelectExpression select)
    {
        if (OuterScope is not null) { RejectOuterOnlyAggregates(select); }
        if (OuterScope is not null && _queryScopes!.HasGroupingCalls) { BindOuterGroupingCalls(select); }
        var queries = BindSubqueries(SubquerySources(select), select);
        var input = PlanSelectCore(select);
        if (select.Locking is { } clause) { input = PlanLockRows(select, clause, (SqlRelationPlan)input); }
        if (select.DistinctOn.Count > 0) { input = PlanDistinctOn((SqlRelationPlan)input); }
        return WrapSubqueries(input, queries);
    }

    private IReadOnlyList<SqlSubqueryBinding> BindSubqueries(IEnumerable<SqlExpression> sources,
        SqlSelectExpression? owner = null, SqlTableReference? dml = null, SqlCorrelationScope? scope = null, bool deferValues = false)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        List<SqlSubqueryBinding>? queries = null;
        List<SqlExpression>? deferredRoots = null;
        foreach (var expression in sources)
        {
            // Parents precede their children. FILTER and PASSING need their
            // child queries to wait until the owning operand is reached.
            if (expression is SqlFunctionCallExpression { Filter: not null } filtered)
            {
                (deferredRoots ??= new()).Add(filtered);
            }
            if (expression is SqlWindowExpression { Function.Filter: not null } window)
            { (deferredRoots ??= new()).Add(window.Function); }
            if (expression is SqlJsonFunctionExpression json && json.Passing.Count != 0)
            {
                deferredRoots ??= new();
                for (int index = 0; index < json.Passing.Count; index++) { deferredRoots.Add(json.Passing[index].Value); }
            }
            if (expression is not (SqlSubqueryExpression or SqlExistsExpression or SqlQuantifiedComparisonExpression or SqlInExpression { Subquery: not null }))
            { continue; }
            queries ??= [];
            bool deferred = deferValues || IsDeferredSource(deferredRoots, expression);
            switch (expression)
            {
                case SqlSubqueryExpression scalar:
                    BindSubquery(scalar, scalar.Select, SqlSubqueryKind.Scalar, false, queries, owner, dml, ref scope, deferred);
                    break;
                case SqlExistsExpression exists:
                    BindSubquery(exists, exists.Subquery, SqlSubqueryKind.Exists, exists.IsNegated, queries, owner, dml, ref scope, deferred);
                    break;
                case SqlQuantifiedComparisonExpression quantified:
                    BindSubquery(quantified, quantified.Subquery, SqlSubqueryKind.Set, false, queries, owner, dml, ref scope, deferred);
                    break;
                case SqlInExpression { Subquery: not null } member:
                    BindSubquery(member, member.Subquery, SqlSubqueryKind.Set, false, queries, owner, dml, ref scope, deferred);
                    break;
            }
        }

        return queries is null ? [] : queries;
    }

    // Keep child binding out of a closure: a stored-only query allocates no scope state.
    private void BindSubquery(SqlExpression source, SqlQueryBodyExpression query, SqlSubqueryKind kind, bool negated,
        List<SqlSubqueryBinding> queries, SqlSelectExpression? owner, SqlTableReference? dml,
        ref SqlCorrelationScope? scope, bool deferred, string? countClause = null)
    {
        if (deferred) { SqlStatementBinding.Include(SqlStatementUsage.DeferredRead); }
        if (source is SqlSubqueryExpression { IsArray: true }) { kind = SqlSubqueryKind.Array; }
        if (_subqueryDepth >= 32)
        {
            throw new SqlUnsupportedQueryException(ErrorMessages.SubqueryNestingDepth, location: source.Location);
        }
        scope ??= CreateCorrelationScope(owner, dml);
        var parent = OuterScope;
        var parentDependencies = OuterDependencies;
        var dependencies = kind == SqlSubqueryKind.Exists && query is SqlSelectExpression existence && IgnoresOutput(existence)
            ? new SqlExistenceDependencies(existence) : new HashSet<int>();
        if (owner is not null)
        {
            if (IsCountSource(owner.Offset, source)) { countClause = "OFFSET"; }
            else if (IsCountSource(owner.Limit, source)) { countClause = LimitClause(owner); }
        }
        // A count can open its own relations. No row of its owner (or an ancestor)
        // is in scope when that owner's row window is initialized.
        OuterScope = countClause is null ? SubqueryScope(scope, owner, source) : null;
        OuterDependencies = dependencies;
        SqlPlan child;
        DatabaseTypeInfo? typeInfo = null;
        string? domainName = null;
        var searchValue = SqlSearchValue.None;
        (_queryScopes ??= new()).Scopes.Push((owner, dml, null));
        _subqueryDepth++;
        try
        {
            child = PlanQuery(query);
            if (kind is SqlSubqueryKind.Scalar or SqlSubqueryKind.Array || kind == SqlSubqueryKind.Set && _functions.Types.HasEnums)
            {
                var column = BindDerivedOutput(child, "scalar", [], query).Columns[0];
                typeInfo = column.Type;
                domainName = column.DomainName;
                searchValue = column.SearchValue;
            }
        }
        catch (SqlPlanningException failure) when (countClause is not null && !failure.HasLocalQualifier &&
            failure.UnresolvedColumn is not null)
        {
            var column = failure.UnresolvedColumn;
            throw SqlEvaluationException.ColumnReferenceNotAllowed(SqlExpressionEvaluator.ColumnName(column), countClause).At(column.Location);
        }
        catch (SqlPlanningException failure) when (countClause is not null && failure.UnresolvedStar is { } star &&
            ReferencesCountOwner(star, scope))
        {
            string name = star.SchemaName is null ? star.TableName : star.SchemaName + "." + star.TableName;
            throw SqlEvaluationException.ColumnReferenceNotAllowed(name + ".*", countClause).At(star.Location);
        }
        finally
        {
            _subqueryDepth--;
            _queryScopes.Scopes.Pop();
            OuterScope = parent;
            OuterDependencies = parentDependencies;
        }
        if (dependencies.Contains(scope.Id) && owner is not null && (owner.Windows.Count > 0 || HasWindows(owner)) && IsFrameOffsetSource(owner, source))
        { throw new SqlPlanningException("CS05081", ErrorMessages.WindowFrameOffsetScope, source.Location); }
        foreach (int dependency in dependencies)
        {
            if (dependency != scope.Id) { parentDependencies?.Add(dependency); }
        }
        var projections = SubqueryProjections(child);
        if (kind is SqlSubqueryKind.Scalar or SqlSubqueryKind.Array or SqlSubqueryKind.Set && projections.Count != 1)
        {
            throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.SubqueryColumnCount, kind == SqlSubqueryKind.Scalar ? "Scalar" : kind == SqlSubqueryKind.Array ? "ARRAY" : source is SqlQuantifiedComparisonExpression quantified ? quantified.Quantifier.ToString().ToUpperInvariant() : "IN", projections.Count), source.Location);
        }
        var type = kind == SqlSubqueryKind.Exists ? DatabaseType.Boolean : projections[0].Type;
        if (kind == SqlSubqueryKind.Array)
        {
            if (searchValue != SqlSearchValue.None)
            { throw new SqlPlanningException("CS05100", ErrorMessages.TextExpressionOnly, source.Location); }
            if (type == DatabaseType.Array || SqlSpatialModifier.IsSpatial(type) || domainName is not null) { throw SqlArray.Invalid(); }
            var element = type == DatabaseType.Null ? SqlArrayFunction.TextElement : typeInfo!;
            typeInfo = new DatabaseTypeInfo(DatabaseType.Array, elementType: element);
            type = DatabaseType.Array;
        }
        var slot = new SqlSubquerySlot(_subquerySlotCount++, kind, kind == SqlSubqueryKind.Exists ? null : projections[0],
            type, typeInfo, domainName)
        {
            Independent = dependencies.Count == 0 && !deferred,
            SearchValue = searchValue,
            HasUnresolvedResult = kind != SqlSubqueryKind.Exists && projections[0].HasUnresolvedResult,
        };
        // The slot keeps the membership element type; the predicate itself produces BOOLEAN.
        _subqueryTypes[source] = kind is SqlSubqueryKind.Scalar or SqlSubqueryKind.Array ? type : DatabaseType.Boolean;
        _subquerySlots[source] = slot;
        var binding = new SqlSubqueryBinding(child, slot.Id, type, slot, kind, negated,
            scope.Id, dependencies.Count > 0, deferred)
        {
            CountPosition = countClause switch
            {
                "LIMIT" => SqlCountPosition.Limit, "OFFSET" => SqlCountPosition.Offset,
                "FETCH" => SqlCountPosition.Fetch, "TOP" => SqlCountPosition.Top, _ => SqlCountPosition.None,
            },
        };
        queries.Add(binding);
    }

    // EXISTS asks only for a row. As in PostgreSQL (simplify_EXISTS_query), its output, order and DISTINCT
    // then have no effect, unless OFFSET counts the rows. A subquery there keeps its slot and its output.
    private bool IgnoresOutput(SqlSelectExpression query)
    {
        if (query.From.Count == 0 || query.Offset is not null || query.DistinctOn.Count > 0 || query.Locking is not null ||
            ViewDefinitionBinding is not null) { return false; }
        foreach (var column in query.Columns) { if (HoldsSubquery(column.Expression)) { return false; } }
        foreach (var key in query.OrderBy) { if (HoldsSubquery(key.Expression)) { return false; } }
        return true;

        static bool HoldsSubquery(SqlExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            return expression is SqlSubqueryExpression or SqlExistsExpression or SqlQuantifiedComparisonExpression or
                SqlInExpression { Subquery: not null } || AnyChild(expression, HoldsSubquery);
        }
    }

    private static bool IsCountSource(SqlExpression? count, SqlExpression source)
        => count is not (null or SqlLiteralExpression or SqlParameterExpression or SqlColumnReferenceExpression) &&
            ContainsNode(count, source);

    private static bool ReferencesCountOwner(SqlQualifiedStarExpression star, SqlCorrelationScope? scope)
    {
        for (; scope is not null; scope = scope.Parent)
        {
            if (scope.Local.QualifiedStarOrdinals(star, allowMissing: true).Count > 0) { return true; }
        }
        return false;
    }

    private static bool IsDeferredSource(List<SqlExpression>? roots, SqlExpression source)
    {
        if (roots is null) { return false; }
        foreach (var root in roots)
        {
            if (ContainsNode(root, source)) { return true; }
        }
        return false;
    }

    /// <summary>
    /// Yields every scalar expression reachable from a statement's clauses, without
    /// descending into a subquery's own select: a child scope binds independently, and
    /// its inner subqueries belong to its own plan.
    /// </summary>
    private static IEnumerable<SqlExpression> SubquerySources(SqlSelectExpression select)
    {
        foreach (var expression in SubqueryRoots(select))
        {
            foreach (var node in WalkSubqueries(expression))
            {
                yield return node;
            }
        }
    }

    private static IEnumerable<SqlExpression> SubqueryRoots(SqlSelectExpression select)
        => select.DistinctOn.Count == 0 && select.Windows.Count == 0 ? OrdinarySubqueryRoots(select) : AllSubqueryRoots(select);

    private static IEnumerable<SqlExpression> AllSubqueryRoots(SqlSelectExpression select)
    {
        foreach (var root in OrdinarySubqueryRoots(select)) { yield return root; }
        foreach (var key in select.DistinctOn) { yield return key; }
        foreach (var root in WindowDefinitionRoots(select)) { yield return root; }
    }

    private static IEnumerable<SqlExpression> WindowDefinitionRoots(SqlSelectExpression select)
    {
        foreach (var window in select.Windows)
        {
            if (window.Specification.Frame?.Start.Offset is { } start) { yield return start; }
            if (window.Specification.Frame?.End.Offset is { } end) { yield return end; }
            foreach (var key in window.Specification.PartitionBy) { yield return key; }
            foreach (var key in window.Specification.OrderBy) { yield return key.Expression; }
        }
    }

    // Keep the iterator state of ordinary queries unchanged: extra yield loops retain
    // extra enumerator fields even when their WINDOW collection is empty.
    private static IEnumerable<SqlExpression> OrdinarySubqueryRoots(SqlSelectExpression select)
    {
        foreach (var column in select.Columns)
        {
            yield return column.Expression;
        }
        if (select.From.Count > 1 || select.From.Count == 1 && (select.From[0].Joins.Count > 0 || select.From[0].Table is SqlJoinedTableReference))
        {
            foreach (var condition in JoinConditions(select))
            {
                yield return condition;
            }
        }
        foreach (var key in select.GroupBy)
        {
            yield return key;
        }
        foreach (var order in select.OrderBy)
        {
            yield return order.Expression;
        }
        if (select.Where is not null)
        {
            yield return select.Where;
        }
        if (select.Having is not null)
        {
            yield return select.Having;
        }
        if (select.Limit is not null)
        {
            yield return select.Limit;
        }
        if (select.Offset is not null)
        {
            yield return select.Offset;
        }
    }

    private static IEnumerable<SqlExpression> CellsOf(IReadOnlyList<IReadOnlyList<SqlExpression>> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            for (int j = 0; j < rows[i].Count; j++) { yield return rows[i][j]; }
        }
    }

    private static IEnumerable<SqlExpression> ScalarSubqueries(IEnumerable<SqlExpression> nodes)
    {
        foreach (var node in nodes) { if (node is SqlSubqueryExpression) { yield return node; } }
    }

    private static IEnumerable<SqlExpression> WalkSubqueries(IEnumerable<SqlExpression> roots)
    {
        foreach (var root in roots)
        {
            foreach (var node in WalkSubqueries(root)) { yield return node; }
        }
    }

    private static IEnumerable<SqlExpression> WalkSubqueries(SqlExpression expression)
    {
        // Each level is a nested iterator, so the stack grows with the tree (#1151).
        RuntimeHelpers.EnsureSufficientExecutionStack();
        yield return expression;

        // Children treats a subquery as opaque, which is what keeps a child scope's
        // own subqueries out of this statement's bindings.
        foreach (var child in Children(expression))
        {
            foreach (var node in WalkSubqueries(child))
            {
                yield return node;
            }
        }
    }

    // Keep the N-input walk's loop state out of SubqueryRoots' iterator object. A stored-only
    // SELECT never creates this iterator and retains its original allocation footprint.
    private static IEnumerable<SqlExpression> JoinConditions(SqlSelectExpression select)
    {
        foreach (var join in SourceJoins(select.From))
        {
            if (join.Condition is not null) { yield return join.Condition; }
        }
    }

    /// <summary>Reads output metadata without executing a child query, including empty results.</summary>
    private static IReadOnlyList<SqlProjection> SubqueryProjections(SqlPlan plan) => QueryOutput(plan).Projections;
}
