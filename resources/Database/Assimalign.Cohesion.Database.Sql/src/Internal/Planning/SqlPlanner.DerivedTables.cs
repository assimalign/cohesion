using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private SqlQueryScopeState? _queryScopes;

    private bool InDerivedScope(SqlRelationReference? derived)
    {
        if (_queryScopes is null) { return false; }
        foreach (var scope in _queryScopes.Scopes)
        {
            if (derived is null ? scope.Derived is not null : ReferenceEquals(scope.Derived, derived)) { return true; }
        }
        return false;
    }

    private bool InDerivedBody => InDerivedScope(null);

    private SqlProjectionMetadata? CaptureProjectionMetadata(SqlCollationCandidate candidate, SqlCatalogColumn? source = null,
        SqlExpression? expression = null, SqlExpressionEvaluator? evaluator = null)
    {
        bool relationOutput = ViewDefinitionBinding is not null || _inferringTableOutput || _inferringAssignment || InDerivedBody ||
            _commonTableState?.BindingOperands is not null || _queryScopes?.SetOperandDepth > 0 ||
            _subqueryDepth > 0 && _functions.Types.HasEnums;
        if (!relationOutput && !_inferringCopyOutput)
        {
            // Ordinary projections need provenance only if DISTINCT or a subquery
            // can still consume a conflict. Keep the common path allocation-free.
            return candidate.IsIndeterminate ? new(candidate, null, null, null) : null;
        }
        SqlType? declared = expression is null || !relationOutput ? null : UnwrapCollation(expression) switch
        {
            SqlCastExpression cast => SqlDefinitionBinder.ResolveExpressionType(cast, _functions),
            SqlJsonFunctionExpression json => evaluator!.JsonReturning(json),
            SqlFunctionCallExpression call when !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName) => evaluator!.ResolveFunction(call)?.ReturnType,
            _ => null,
        };
        return new(candidate, source, expression is null ? null : evaluator!.OutputTypeInfo(expression),
            source?.DomainName ?? (declared is { IsDomain: true } ? declared.Name : expression is null ? null : evaluator!.OutputDomainName(expression)));
    }

    private SqlRelationSource BindDerivedTable(SqlDerivedTableReference derived, SqlSelectExpression? owner,
        SqlLateralScope? lateral = null)
    {
        if (_subqueryDepth >= 32)
        {
            throw new SqlUnsupportedQueryException(ErrorMessages.SubqueryNestingDepth, location: derived.Query.Location);
        }
        var parent = OuterScope;
        var parentDependencies = OuterDependencies;
        // SqlExpression maps an absent source span to 0..0. An authored star always
        // occupies a token; only the parser's aliased join group has this empty star.
        var dependencies = lateral is not null && derived.Query is SqlSelectExpression
            { Columns: [{ Expression: SqlStarExpression { Location: { Start: 0, End: 0 } } }] } group
            ? new SqlLateralGroupPrefix(group, lateral) : new HashSet<int>();
        OuterDependencies = dependencies;
        if (lateral is not null && dependencies is not SqlLateralGroupPrefix) { OuterScope = lateral; }
        (_queryScopes ??= new()).Scopes.Push((owner, null, derived));
        _subqueryDepth++;
        try
        {
            int reads = RecursiveReads;
            var child = PlanQuery(derived.Query);
            var source = BindDerivedOutput(child, derived.Alias!, derived.Columns, derived.Query, dependencies.Count > 0);
            if (RecursiveReads != reads) { source = new SqlRelationSource(source.Derived! with { ReadsRecursiveQuery = true }); }
            KeepLargeValues(child);
            if (lateral is not null && dependencies.Remove(lateral.Id))
            {
                source = new SqlRelationSource(lateral.Bind(source.Derived!));
            }
            parentDependencies?.UnionWith(dependencies);
            return source;
        }
        catch (SqlPlanningException exception) when (!derived.IsLateral && !exception.HasLocalQualifier &&
            (exception.UnresolvedColumn is not null || exception.UnresolvedStar is not null))
        {
            CheckMissingLateral(exception, owner, derived, parentDependencies);
            throw;
        }
        finally
        {
            _subqueryDepth--;
            _queryScopes.Scopes.Pop();
            OuterScope = parent;
            OuterDependencies = parentDependencies;
        }
    }

    private SqlRelationSource BindDerivedOutput(SqlPlan child, string relationName, IReadOnlyList<string> names, SqlQueryBodyExpression query,
        bool isCorrelated = false, bool storedNames = false)
    {
        var output = QueryOutput(child);
        var projections = output.Projections;
        if (names.Count > 0 && names.Count != projections.Count)
        {
            throw new SqlPlanningException("CS05013",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DerivedColumnCount, relationName, projections.Count, names.Count), query.Location);
        }
        var columns = new SqlCatalogColumn[projections.Count];
        SqlExpressionEvaluator? scope = null;
        for (int i = 0; i < columns.Length; i++)
        {
            var projection = projections[i];
            var inherited = projection.Metadata?.SourceColumn ?? (projection.ColumnOrdinal is int ordinal ? output.Columns[ordinal] : null);
            if (inherited is null && projection.Expression is { } expression &&
                UnwrapCollation(expression) is SqlColumnReferenceExpression reference)
            {
                scope ??= new SqlExpressionEvaluator(output.Columns, _parameters, output.Bindings,
                    defaultCollation: _catalog.DefaultCollation, subquerySlots: _subquerySlots,
                    functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants,
                    outerScope: OuterScope, outerDependencies: OuterDependencies);
                inherited = scope.ColumnMetadata(reference);
            }
            SqlType? declaredType = null;
            if (projection.Expression is { } projected)
            {
                var value = UnwrapCollation(projected);
                if (value is SqlCastExpression cast) { declaredType = SqlDefinitionBinder.ResolveExpressionType(cast, _functions); }
                else if (value is SqlJsonFunctionExpression json) { declaredType = (scope ?? ScopelessEvaluator).JsonReturning(json); }
                else if (value is SqlFunctionCallExpression call && !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName))
                {
                    scope ??= new SqlExpressionEvaluator(output.Columns, _parameters, output.Bindings,
                        defaultCollation: _catalog.DefaultCollation, subquerySlots: _subquerySlots, functions: _functions,
                        cancellationToken: _cancellationToken, outerScope: OuterScope, outerDependencies: OuterDependencies, foldConstants: FoldQueryConstants);
                    if (scope.ResolveFunction(call)?.ReturnType is { IsPseudo: false } result) { declaredType = result; }
                }
            }
            DatabaseTypeInfo? inferredType = null;
            if (declaredType is null && projection.Expression is { } resultExpression && projection.Metadata?.TypeInfo is null && inherited is null)
            {
                scope ??= new SqlExpressionEvaluator(output.Columns, _parameters, output.Bindings,
                    defaultCollation: _catalog.DefaultCollation, subquerySlots: _subquerySlots, functions: _functions,
                    cancellationToken: _cancellationToken, outerScope: OuterScope, outerDependencies: OuterDependencies, foldConstants: FoldQueryConstants);
                inferredType = scope.OutputTypeInfo(resultExpression);
            }
            var type = projection.Metadata?.TypeInfo ?? inherited?.Type ?? declaredType?.Storage
                ?? inferredType ?? (projection.Expression as SqlCastExpression)?.TargetTypeInfo ?? projection.OutputStorage();
            // PostgreSQL parse_relation.c:1715-1721 takes metadata from the projected
            // expression. Default strength must not become a declared column override.
            var candidate = (type.ElementType ?? type).Type is DatabaseType.String or DatabaseType.Character
                ? (projection.Metadata?.Collation ?? default).Resolve(null) : default;
            string name = names.Count == 0 ? projection.Name : names[i];
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new SqlPlanningException("CS05013", ErrorMessages.DerivedColumnName, projection.Expression?.Location ?? query.Location);
            }
            columns[i] = new SqlCatalogColumn(name,
                type, projection.IsNullable,
                collation: candidate.Priority >= 2 ? candidate.Collation : null,
                domainName: projection.Metadata?.DomainName ?? inherited?.DomainName ?? (declaredType is { IsDomain: true } ? declaredType.Name : null))
            {
                HasUnresolvedResult = projection.HasUnresolvedResult,
                Spatial = inherited?.Spatial ?? declaredType?.Spatial,
                SearchValue = inherited?.SearchValue ?? SqlExpressionEvaluator.SearchOutput(projection.Value, declaredType),
                HasSynthesizedName = (names.Count == 0 || storedNames && name == projection.Name) &&
                    (!projection.HasOutputName || projection.HasSynthesizedName),
            };
        }
        return new SqlRelationSource(new SqlDerivedRelation(relationName, child, columns, isCorrelated));
    }

    private IReadOnlyList<SqlSubqueryBinding> BindDmlSubqueries(SqlExpression? where, SqlTableReference table)
    {
        return BindSubqueries(where is null ? [] : WalkSubqueries(where), dml: table);
    }

    private void CheckMissingLateral(SqlPlanningException exception, SqlSelectExpression? owner,
        SqlRelationReference derived, HashSet<int>? parentDependencies)
    {
        var column = exception.UnresolvedColumn;
        var star = exception.UnresolvedStar;
        var sibling = owner is null ? null : FindPrecedingSibling(owner, derived, column, star);
        if (sibling is null && parentDependencies is SqlLateralGroupPrefix prefix && ReferenceEquals(owner, prefix.Owner))
        { sibling = prefix.Scope.FindSibling(column, star); }
        if (sibling is { } match)
        {
            bool unqualified = column is { TableAlias: null };
            string message = unqualified
                ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.DerivedColumnOuterReference, column!.ColumnName, match.Name)
                : string.Format(CultureInfo.CurrentCulture, ErrorMessages.DerivedTableOuterReference, match.Name);
            if (match.CanSeeWithLateral)
            { message += " " + (unqualified ? ErrorMessages.DerivedColumnLateralHint : ErrorMessages.DerivedTableLateralHint); }
            throw new SqlPlanningException("CS01073", message, column?.Location ?? star?.Location);
        }
    }

    private (string Name, bool CanSeeWithLateral)? FindPrecedingSibling(SqlSelectExpression select, SqlRelationReference derived,
        SqlColumnReferenceExpression? column, SqlQualifiedStarExpression? star)
    {
        foreach (var relation in SourceRelations(select.From))
        {
            if (ReferenceEquals(relation, derived)) { break; }
            if (column is not null ? ReferenceBindsTo(relation, column, select)
                : SqlExpressionEvaluator.MatchesQualifier(relation, star!.TableName, star.SchemaName) &&
                    (star.SchemaName is null || ResolveRelation(relation, select).Derived is not { IsCommonTable: true }))
            {
                string name = relation.Alias ?? ResolveRelation(relation, select).Name;
                return (name, !select.From.Exists(item => CrossesOuterJoin(item, relation, derived)));
            }
        }
        return null;
    }

    // Used only for a located missing-keyword diagnostic. PostgreSQL suppresses
    // its hint where adding LATERAL still leaves a RIGHT/FULL boundary.
    private static bool CrossesOuterJoin(SqlFromItem item, SqlRelationReference source, SqlRelationReference body)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (item.Table is SqlJoinedTableReference first && CrossesOuterJoin(first.Item, source, body)) { return true; }
        bool left = HoldsRelation(item.Table, source);
        foreach (var join in item.Joins)
        {
            if (left && join.JoinType is SqlJoinType.RightOuter or SqlJoinType.FullOuter && HoldsRelation(join.Table, body)) { return true; }
            if (join.Table is SqlJoinedTableReference right && CrossesOuterJoin(right.Item, source, body)) { return true; }
            left |= HoldsRelation(join.Table, source);
        }
        return false;
    }

    private static bool HoldsRelation(SqlRelationReference reference, SqlRelationReference relation)
    {
        foreach (var leaf in RelationLeaves(reference))
        {
            if (leaf.Equals(relation)) { return true; }
        }
        return false;
    }

    private bool ReferenceBindsTo(SqlRelationReference reference, SqlColumnReferenceExpression column, SqlSelectExpression owner)
    {
        if (InDerivedScope(reference) || !SqlExpressionEvaluator.MatchesQualifier(reference, column))
        {
            return false;
        }
        try
        {
            var source = ResolveRelation(reference, owner);
            if (source.Derived is { IsCommonTable: true } && column.SchemaName is not null) { return false; }
            var scope = new SqlExpressionEvaluator(source.Columns, _parameters, relation: reference);
            scope.ResolveColumn(column);
            return true;
        }
        // A diagnostic probe cannot establish a binding through an invalid sibling.
        // Its own planning will report that failure if this statement reaches it.
        catch (SqlPlanningException) { return false; }
        catch (SqlUnsupportedQueryException) { return false; }
    }

    /// <summary>The output contract shared by subqueries, derived tables and INSERT sources.</summary>
    private static (IReadOnlyList<SqlProjection> Projections, IReadOnlyList<SqlCatalogColumn> Columns,
        IReadOnlyList<SqlRelationBinding>? Bindings) QueryOutput(SqlPlan plan)
    {
        if (RowSource(plan) is not SqlRelationPlan relation)
        {
            throw new SqlPlanningException("CS05013", ErrorMessages.QuerySourceRequired);
        }
        return (relation.OutputProjections, relation.OutputColumns, relation.OutputBindings);
    }

    /// <summary>
    /// Lets the rows of a derived table, a view or a CTE keep the markers of values stored outside
    /// their rows, so that a column the enclosing query never uses is never read. The plan is new
    /// and has no other holder yet, so its projections are marked in place.
    /// </summary>
    /// <param name="body">The plan of the relation's body.</param>
    private static void KeepLargeValues(SqlPlan body)
    {
        var projections = RowSource(body) switch
        {
            SqlSelectPlan select => select.Projections,
            SqlJoinPlan join => join.Projections,
            _ => [],
        };
        for (int index = 0; index < projections.Count; index++)
        {
            projections[index].KeepsLargeValue = projections[index].ColumnOrdinal is not null;
        }
    }

    // The plan that makes a body's rows, below the wrappers that prepare its subqueries and CTEs.
    private static SqlPlan RowSource(SqlPlan plan)
    {
        while (true)
        {
            switch (plan)
            {
                case SqlSubqueryPlan wrapper: plan = wrapper.Input; break;
                case SqlCorrelatedSubqueryPlan correlated: plan = correlated.Input; break;
                case SqlWithPlan with: plan = with.Input; break;
                default: return plan;
            }
        }
    }
}
