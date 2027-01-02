using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private SqlPlan PlanConstantSelect(SqlSelectExpression select)
    {
        var evaluator = new SqlExpressionEvaluator([], _parameters, defaultCollation: _catalog.DefaultCollation,
            subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants,
            outerScope: OuterScope, outerDependencies: OuterDependencies);
        foreach (var column in select.Columns)
        {
            if (column.Expression is SqlQualifiedStarExpression star) { QualifiedStarColumns(evaluator, star, out _); }
        }
        if (select.Columns.Exists(column => column.Expression is SqlStarExpression))
        {
            throw new SqlPlanningException("CS05013", ErrorMessages.ConstantQueryWildcard, select.Location);
        }
        if (ViewDefinitionBinding is not null) { CaptureViewSelect(select, [], null, null, evaluator); }
        if (select.GroupBy.Count > 0 || select.Having is not null || ProjectsOrOrdersByAggregate(select))
        {
            return PlanGroup(select, null, null, [], null, evaluator, []);
        }
        ValidateWindowDefinitions(select, evaluator);
        if (HasWindows(select)) { return PlanWindowSelect(select, null, null, [], null, evaluator, []); }
        var projections = new List<SqlProjection>(select.Columns.Count);
        foreach (var column in select.Columns)
        {
            if (column.Expression is SqlQualifiedStarExpression star)
            {
                BindQualifiedStar(projections, star, evaluator);
                continue;
            }
            ValidateExpression(column.Expression, evaluator, _subqueryTypes);
            var value = evaluator.Bind(column.Expression, out var collation, out var candidate);
            var siblingColumn = value is SqlBoundOuterColumn outer && IsLateralScope(outer.Reference.Scope) ? outer.Reference.Column : null;
            string name = column.Alias ?? siblingColumn?.Name ?? $"column{projections.Count + 1}";
            var type = evaluator.ProjectionType(column.Expression);
            projections.Add(new SqlProjection(name, null, column.Expression, type)
            {
                Value = value, Collation = collation, Metadata = CaptureProjectionMetadata(candidate, expression: column.Expression, evaluator: evaluator),
                HasUnresolvedResult = evaluator.HasUnresolvedResult(column.Expression),
                HasOutputName = column.Alias is not null || column.Expression is SqlColumnReferenceExpression,
                // A sibling reference carries the visible column's name. Enclosing-only
                // references retain their columnN display name and its NATURAL provenance.
                HasSynthesizedName = column.Alias is null && (column.Expression is not SqlColumnReferenceExpression reference ||
                    !string.Equals(name, reference.ColumnName, StringComparison.OrdinalIgnoreCase) ||
                    evaluator.ColumnMetadata(reference).HasSynthesizedName),
                MaxLength = evaluator.MaximumLengthOf(column.Expression, type, out var elementType),
                ElementType = elementType, IsNullable = siblingColumn?.IsNullable ?? true,
            });
        }
        SqlBoundExpression? where = null;
        if (select.Where is not null)
        {
            ValidatePredicate(select.Where, evaluator, "WHERE", _subqueryTypes);
            where = evaluator.BindPredicate(select.Where);
        }
        var outputSlots = BindOrderByProjections(select, projections, 0, evaluator);
        CaptureViewOrdering(select, [], null, evaluator, outputSlots);
        for (int i = 0; i < select.DistinctOn.Count; i++) { ValidateExpression(select.DistinctOn[i], evaluator, _subqueryTypes, outputSlots); }
        foreach (var order in select.OrderBy) { ValidateExpression(order.Expression, evaluator, _subqueryTypes, outputSlots); }
        return new SqlConstantPlan(projections, where,
            BindSelectOrdering(select, evaluator, projections, outputSlots, 0),
            BindCount(select.Limit, LimitClause(select)), BindCount(select.Offset, "OFFSET"), select.IsDistinct, outputSlots);
    }

    private SqlPlan PlanCommonTables(IReadOnlyList<SqlCommonTableExpression> definitions, SqlQueryExpression statement)
    {
        var state = _commonTableState!;
        var previous = (state.Relations, state.Future, state.Dependencies, state.BindingOperands, state.BindingUnused, state.InRecursiveScope);
        state.Relations = previous.Relations is null
            ? new(StringComparer.OrdinalIgnoreCase) : new(previous.Relations, StringComparer.OrdinalIgnoreCase);
        state.Future = new(StringComparer.OrdinalIgnoreCase);
        var dependencies = new Dictionary<SqlDerivedRelation, HashSet<SqlDerivedRelation>>(ReferenceEqualityComparer.Instance);
        Dictionary<SqlDerivedRelation, HashSet<string>>? reads = null;
        var ordered = new List<SqlDerivedRelation>();
        int statementReads = state.RecursiveReads;
        try
        {
            foreach (var definition in definitions)
            {
                if (!state.Future.Add(definition.Name))
                {
                    throw new SqlPlanningException("CS01026", string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.CteDuplicateName, definition.Name), definition.Location);
                }
            }
            HashSet<SqlCommonTableExpression>? recursive = null;
            var bindingOrder = definitions[0].IsRecursiveScope ? OrderRecursiveDefinitions(definitions, out recursive) : definitions;
            // The recursive reader walks the written operands, including the anchor.
            state.InRecursiveScope |= recursive is { Count: > 0 };
            // PostgreSQL parse_cte.c:214-229 analyzes non-recursive definitions in
            // declaration order and publishes each only after its body is bound.
            foreach (var definition in bindingOrder)
            {
                state.Future.Remove(definition.Name); // Plain WITH can still resolve a stored self-name.
                state.Dependencies = new(ReferenceEqualityComparer.Instance);
                state.BindingOperands = CollectCommonTableOperands(definition.Body);
                state.BindingUnused = !state.Referenced.Contains(definition);
                // Validate every definition. Only the materialized dependency
                // closure below contributes to the statement's spill decision.
                using var binding = new SqlStatementBinding(_functions, SqlStatementBinding.CollectTables);
                ValidateFunctionCalls(definition.Body, allowNextValue: false);
                int before = state.RecursiveReads;
                SqlDerivedRelation relation;
                if (recursive?.Contains(definition) == true) { relation = BindRecursiveDefinition(definition); }
                else
                {
                    var query = PlanQuery(definition.Body);
                    relation = BindDerivedOutput(query, definition.Name, definition.Columns, definition.Body).Derived! with
                    { IsCommonTable = true, ReadsRecursiveQuery = state.RecursiveReads != before };
                    KeepLargeValues(query);
                }
                relation.Query.StatementUsage = binding.Usage;
                dependencies.Add(relation, state.Dependencies);
                if (binding.Tables is { } tables) { (reads ??= new(ReferenceEqualityComparer.Instance)).Add(relation, tables); }
                state.Relations[definition.Name] = relation;
                ordered.Add(relation);
            }
            state.BindingOperands = null;
            state.BindingUnused = previous.BindingUnused;
            state.Dependencies = new(ReferenceEqualityComparer.Instance);
            // A definition is read where the statement below names it, not where it is defined.
            state.RecursiveReads = statementReads;
            var input = statement is SqlQueryBodyExpression body ? PlanQueryBody(body) : PlanStatementCore(statement);
            var reachable = new HashSet<SqlDerivedRelation>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<SqlDerivedRelation>(state.Dependencies);
            while (pending.TryPop(out var relation))
            {
                if (!reachable.Add(relation)) { continue; }
                if (dependencies.TryGetValue(relation, out var children))
                {
                    SqlStatementBinding.Include(relation.Query.StatementUsage, reads?.GetValueOrDefault(relation));
                    foreach (var dependency in children) { pending.Push(dependency); }
                }
                else { previous.Dependencies?.Add(relation); }
            }
            var relations = ordered.FindAll(reachable.Contains);
            // Keep WITH outside the source when ON CONFLICT may also read its relations.
            return input is SqlInsertSelectPlan { OnConflict: null } insert
                ? insert with { Source = new SqlWithPlan(insert.Source, relations) } : new SqlWithPlan(input, relations);
        }
        finally
        {
            (state.Relations, state.Future, state.Dependencies, state.BindingOperands, state.BindingUnused, state.InRecursiveScope) = previous;
        }
    }

    private HashSet<SqlSelectExpression> CollectCommonTableOperands(SqlQueryBodyExpression query)
    {
        // Capture the direct operands' projection metadata in this CTE binding scope.
        // Scalar subqueries and derived tables bind their own query scopes.
        var operands = new HashSet<SqlSelectExpression>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<SqlQueryBodyExpression>();
        pending.Push(query);
        while (pending.TryPop(out var body))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (body is SqlSetOperationExpression set) { pending.Push(set.Right); pending.Push(set.Left); }
            else { operands.Add((SqlSelectExpression)body); }
        }
        return operands;
    }

    // Stored-only planners retain one nullable reference; WITH alone allocates its scope state.
    [global::System.Diagnostics.DebuggerDisplay("CommonTableState")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanner.CommonTableState.DebugView))]
    private sealed class CommonTableState
    {
        internal CommonTableState(HashSet<SqlCommonTableExpression> referenced) { Referenced = referenced; }

        internal HashSet<SqlCommonTableExpression> Referenced { get; }
        internal Dictionary<string, SqlDerivedRelation>? Relations { get; set; }
        internal HashSet<string>? Future { get; set; }
        internal HashSet<SqlDerivedRelation>? Dependencies { get; set; }
        internal HashSet<SqlSelectExpression>? BindingOperands { get; set; }
        internal bool BindingUnused { get; set; }
        internal bool InRecursiveScope { get; set; }
        internal int RecursiveReads { get; set; }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanner.CommonTableState value)
            {
                _ = value;
            }
        }
    }
}
