using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Execution.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private SqlPlan PlanGroup(SqlSelectExpression select, SqlCatalogTable? table,
        SqlSystemViewDefinition? view, IReadOnlyList<SqlCatalogColumn> columns,
        IReadOnlyList<SqlRelationBinding>? bindings, SqlExpressionEvaluator evaluator, IReadOnlyList<SqlJoinStep> steps, SqlJoinTree? tree = null)
    {
        bool extended = false;
        extended |= _queryScopes?.GroupingCalls?.TryGetValue(select, out var outerCalls) == true && outerCalls.Count > 0;
        for (int i = 0; i < select.GroupBy.Count; i++) { extended |= select.GroupBy[i] is SqlGroupingSetExpression; }
        for (int i = 0; i < select.Columns.Count; i++) { extended |= ContainsGrouping(select.Columns[i].Expression); }
        if (select.Having is not null) { extended |= ContainsGrouping(select.Having); }
        for (int i = 0; i < select.OrderBy.Count; i++) { extended |= ContainsGrouping(select.OrderBy[i].Expression); }
        for (int i = 0; i < select.DistinctOn.Count; i++) { extended |= ContainsGrouping(select.DistinctOn[i]); }
        for (int i = 0; i < select.Windows.Count; i++)
        {
            var definition = select.Windows[i].Specification;
            for (int k = 0; k < definition.PartitionBy.Count; k++) { extended |= ContainsGrouping(definition.PartitionBy[k]); }
            for (int k = 0; k < definition.OrderBy.Count; k++) { extended |= ContainsGrouping(definition.OrderBy[k].Expression); }
        }
        return extended ? PlanGroupingSets(select, table, view, columns, bindings, evaluator, steps, tree)
            : PlanPlainGroup(select, table, view, columns, bindings, evaluator, steps, tree);
    }

    /// <summary>Binds aggregation above a normal filtered relation plan.</summary>
    private SqlPlan PlanPlainGroup(SqlSelectExpression select, SqlCatalogTable? table,
        SqlSystemViewDefinition? view, IReadOnlyList<SqlCatalogColumn> columns,
        IReadOnlyList<SqlRelationBinding>? bindings, SqlExpressionEvaluator evaluator, IReadOnlyList<SqlJoinStep> steps, SqlJoinTree? tree = null)
    {
        foreach (var key in select.GroupBy)
        {
            if (ContainsAggregate(key))
            {
                throw new SqlPlanningException("CS05017", ErrorMessages.SqlPlannerPlanGroupSqlPlanning, key.Location);
            }
            ValidateExpression(key, evaluator, _subqueryTypes);
        }
        if (select.Where is not null)
        {
            ValidatePredicate(select.Where, evaluator, "WHERE", _subqueryTypes);
        }

        var aggregates = new List<(SqlFunctionCallExpression Call, SqlAggregateFunction Function)>();
        var slots = new Dictionary<SqlExpression, int>();
        var projections = new List<SqlProjection>(select.Columns.Count);
        foreach (var column in select.Columns)
        {
            BindSlots(column.Expression);
            string name = column.Alias ?? (column.Expression switch
            {
                SqlColumnReferenceExpression reference => reference.ColumnName,
                SqlFunctionCallExpression call when IsAggregate(call) => call.FunctionName.ToLowerInvariant(),
                _ => $"column{projections.Count + 1}",
            });
            projections.Add(new SqlProjection(name, null, column.Expression, HasAlternativeResult(column.Expression)
                ? DatabaseType.Null : GroupExpressionType(column.Expression, columns, evaluator, grouped: true))
            {
                HasOutputName = column.Alias is not null || column.Expression is SqlColumnReferenceExpression ||
                    column.Expression is SqlFunctionCallExpression namedCall && IsAggregate(namedCall),
                HasSynthesizedName = column.Alias is null && column.Expression is SqlColumnReferenceExpression inheritedName &&
                    evaluator.ColumnMetadata(inheritedName).HasSynthesizedName,
                MaxLength = evaluator.MaximumLengthOf(column.Expression, out var elementType),
                ElementType = elementType,
                // A bare COUNT never returns NULL, even over no rows; every other projection may.
                IsNullable = !(column.Expression is SqlFunctionCallExpression projected && IsAggregate(projected)
                    && aggregates[slots[projected] - select.GroupBy.Count].Function.IsNeverNull),
            });
        }
        // Bind every select-list aggregate before matching whole window keys to targets,
        // including targets written after the window that uses them.
        if (HasWindows(select))
        {
            var names = NamedWindows(select);
            foreach (var window in WindowExpressions(select))
            {
                var windowKeys = WindowKeysOf(window, names);
                foreach (var key in windowKeys.Partition) { BindKey(key); }
                foreach (var key in windowKeys.Order) { BindKey(key.Expression); }
            }
        }
        foreach (var definition in select.Windows)
        {
            foreach (var key in definition.Specification.PartitionBy) { BindKey(key); }
            foreach (var key in definition.Specification.OrderBy) { BindKey(key.Expression); }
        }
        if (select.Having is not null)
        {
            BindSlots(select.Having);
        }

        var orderByProjections = BindOrderByProjections(select, projections, columns.Count);
        CaptureViewOrdering(select, columns, bindings, evaluator, orderByProjections);
        for (int i = 0; i < select.DistinctOn.Count; i++) { BindKey(select.DistinctOn[i], orderByProjections); }
        foreach (var order in select.OrderBy)
        {
            BindKey(order.Expression, orderByProjections);
        }

        // Every slot is known now. The input relation, the keys and the aggregates' operands bind
        // over the source row; HAVING, the projections and ORDER BY over the grouped row (keys,
        // then aggregate results, then the projected outputs that ordering may name). Both scopes
        // resolve columns through the same relation references as the input scope.
        var sourceScope = new SqlExpressionEvaluator(columns, _parameters, bindings, defaultCollation: _catalog.DefaultCollation,
            subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants,
            outerScope: OuterScope, outerDependencies: OuterDependencies, relation: select.From.Count == 0 ? null : select.From[0].Table);
        // A call over a key or an aggregate result resolves by the slot's type over the input row,
        // as the same call does outside a grouping: describe(COUNT(*)) is describe(BIGINT).
        var groupScope = new SqlExpressionEvaluator(columns, _parameters, bindings, slots, _catalog.DefaultCollation,
            subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants,
            outerScope: OuterScope, outerDependencies: OuterDependencies, slotScope: sourceScope, groupedOutput: true, relation: select.From.Count == 0 ? null : select.From[0].Table);

        var source = columns.Select((column, index) => PassThrough(column.Name, index, columns, sourceScope)).ToArray();
        var where = select.Where is null ? null : evaluator.BindPredicate(select.Where);
        SqlPlan input = bindings is not null
            ? PushJoinPredicates(new SqlJoinPlan(bindings, columns, steps, source, where, [], null, null, false) { Tree = tree })
            : view is not null
                ? new SqlSystemViewPlan(view, source, where, [], null, null, false)
                : table is null
                    ? new SqlConstantPlan(source, where, [], null, null, false, null)
                    : new SqlSelectPlan(table, source, where, [], null, null, false, SelectAccessPath(table, select.Where, HasOuterAccessScope ? evaluator : null));

        var keys = new SqlBoundKey[select.GroupBy.Count];
        for (int i = 0; i < keys.Length; i++)
        {
            var value = sourceScope.Bind(select.GroupBy[i], out SqlBoundCollation collation);
            keys[i] = new SqlBoundKey(value, collation);
        }
        sourceScope.RememberSearchKeys(keys);

        var boundAggregates = new SqlGroupAggregate[aggregates.Count];
        for (int i = 0; i < boundAggregates.Length; i++)
        {
            var (call, function) = aggregates[i];
            SqlBoundExpression[] arguments;
            SqlBoundCollation collation;
            if (function is SqlStringAggregateFunction)
            {
                arguments = new SqlBoundExpression[call.Arguments.Count];
                arguments[0] = sourceScope.Bind(call.Arguments[0], out collation);
                for (int j = 1; j < arguments.Length; j++) { arguments[j] = sourceScope.Bind(call.Arguments[j]); }
            }
            else if (function is SqlJsonAggregateFunction)
            {
                arguments = sourceScope.BindJsonConstructorArguments(call.Arguments);
                collation = default;
            }
            else
            {
                arguments = sourceScope.BindArguments(call.Arguments, out collation,
                    statisticsInput: function is SqlStatisticsFunction);
            }
            sourceScope.BindParameterCoercions(function, arguments, collation);
            boundAggregates[i] = new SqlGroupAggregate(call, function, arguments,
                SqlFunctionResolver.CoercionTargets(function, arguments.Length), collation, _functions.Database, BindOrdering(call.OrderBy, sourceScope, collectionAggregate: function is SqlJsonAggregateFunction or SqlArrayAggregateFunction),
                call.Quantifier == SqlSetQuantifier.Distinct ? call.Arguments.Select(sourceScope.BindCollation).ToArray() : [],
                call.Filter is null ? null : sourceScope.BindPredicate(call.Filter))
            { ReturnsJsonbElement = evaluator.ReturnsApplicationJsonbElement(function, call) };
        }

        var windows = HasWindows(select) ? BindWindows(select, groupScope, slots, keys.Length + boundAggregates.Length) : null;
        for (int i = 0; i < projections.Count; i++)
        {
            var value = groupScope.Bind(projections[i].Expression!, out SqlBoundCollation collation, out var candidate);
            projections[i] = projections[i] with { Value = value, Collation = collation,
                Type = HasAlternativeResult(projections[i].Expression!)
                    ? GroupExpressionType(projections[i].Expression!, columns, groupScope, grouped: true) : projections[i].Type,
                Metadata = CaptureProjectionMetadata(candidate,
                    UnwrapCollation(projections[i].Expression!) is SqlColumnReferenceExpression column ? evaluator.ColumnMetadata(column) : null,
                    projections[i].Expression, evaluator) };
        }

        if (select.Having is not null) { ValidatePredicate(select.Having, groupScope, "HAVING", _subqueryTypes); }
        var having = select.Having is null ? null : groupScope.BindPredicate(select.Having);
        var ordering = BindSelectOrdering(select, groupScope, projections, orderByProjections, keys.Length + boundAggregates.Length);

        var result = new SqlGroupPlan(input, columns, bindings, keys, boundAggregates, projections,
            having, ordering, BindCount(select.Limit, LimitClause(select)), BindCount(select.Offset, "OFFSET"),
            select.IsDistinct);
        return windows is null ? result : FinishWindowGroup(select, result, groupScope, windows, keys.Length + boundAggregates.Length, orderByProjections);

        void BindKey(SqlExpression expression, IReadOnlyDictionary<SqlExpression, int>? outputSlots = null)
        {
            if (outputSlots is null || !outputSlots.ContainsKey(expression))
            {
                // Ordinary nonvolatile calls still reach FindIndex. COUNT(*) and SUM(column)
                // walk without allocating; each compound node of a bound aggregate's input costs one iterator per key.
                for (int i = 0; i < aggregates.Count; i++)
                {
                    if (!HasVolatileAggregateInputs(aggregates[i].Call, evaluator)) { continue; }
                    if (ContainsAggregate(expression)) { ReuseKeyAggregateSlots(expression, select, evaluator, slots, outputSlots); }
                    break;
                }
            }
            BindSlots(expression, outputSlots);
        }

        void BindSlots(SqlExpression expression, IReadOnlyDictionary<SqlExpression, int>? outputSlots = null)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (outputSlots is not null && outputSlots.ContainsKey(expression))
            {
                return;
            }
            if (expression is SqlWindowExpression window)
            {
                foreach (var argument in Children(window.Function)) { if (argument is not SqlStarExpression) { BindSlots(argument); } }
                return;
            }
            if (expression is SqlFunctionCallExpression call && IsAggregate(call))
            {
                // Named window keys can visit the same syntax node more than once. This is
                // one written occurrence, even when its volatile inputs forbid structural reuse.
                if (slots.ContainsKey(call)) { return; }
                if (call.Filter is not null)
                {
                    if (ContainsAggregate(call.Filter))
                    {
                        throw new SqlPlanningException("CS05073", ErrorMessages.FilterContainsAggregate, call.Filter.Location);
                    }
                    ValidatePredicate(call.Filter, evaluator, "FILTER", _subqueryTypes);
                }
                // The overload is chosen by its arguments' types over the input row: SUM and AVG
                // take a numeric argument, so SUM over text fails here with CS01006, whatever
                // the rows (#1189). The grouping executor creates the chosen function's accumulators.
                if (call.FunctionName.Equals("LISTAGG", StringComparison.OrdinalIgnoreCase) &&
                    (!call.HasWithinGroupOrdering || call.OrderBy.Count == 0))
                {
                    throw new SqlPlanningException("CS00003", ErrorMessages.ListaggRequiresWithinGroup, call.Location);
                }
                var function = (SqlAggregateFunction)evaluator.ResolveFunction(call)!;
                foreach (var argument in Children(call))
                {
                    if (ContainsAggregate(argument))
                    {
                        throw new SqlPlanningException("CS05017", ErrorMessages.SqlPlannerPlanGroupSqlPlanning2, call.Location);
                    }
                    if (argument is not SqlStarExpression)
                    {
                        ValidateExpression(argument, evaluator, _subqueryTypes);
                    }
                }
                if (call.Quantifier == SqlSetQuantifier.Distinct && call.OrderBy.Any(key =>
                    !call.Arguments.Any(argument => SameGroupExpression(argument, key.Expression, evaluator))))
                {
                    throw new SqlPlanningException("CS05032", ErrorMessages.DistinctOrderingArgument, call.Location);
                }
                if (function is SqlStringAggregateFunction && call.Arguments.Count > 1 &&
                    call.Arguments[1] is not (SqlLiteralExpression { LiteralType: SqlLiteralType.String or SqlLiteralType.Null } or SqlParameterExpression))
                {
                    throw new SqlUnsupportedQueryException(ErrorMessages.StringAggregateDelimiter, location: call.Arguments[1].Location);
                }
                bool volatileInputs = HasVolatileAggregateInputs(call, evaluator);
                int index = volatileInputs ? -1 : aggregates.FindIndex(candidate => SameGroupExpression(candidate.Call, call, evaluator));
                if (index < 0)
                {
                    index = aggregates.Count;
                    aggregates.Add((call, function));
                }
                slots[expression] = select.GroupBy.Count + index;
                return;
            }
            for (int i = 0; i < select.GroupBy.Count; i++)
            {
                // An alias-bearing expression is evaluated over completed outputs;
                // comparing it against source keys would rebind the alias as a column.
                if (!ContainsOutput(expression) && SameGroupExpression(expression, select.GroupBy[i], evaluator))
                {
                    ValidateExpression(expression, evaluator, _subqueryTypes);
                    slots[expression] = i;
                    return;
                }
            }
            if (expression is SqlColumnReferenceExpression reference)
            {
                if (evaluator.IsOuterColumn(reference)) { return; }
                throw new SqlPlanningException("CS05017", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlPlannerPlanGroupSqlPlanning3, reference.ColumnName), reference.Location);
            }
            if (expression is SqlStarExpression or SqlQualifiedStarExpression)
            {
                throw new SqlPlanningException("CS05017", ErrorMessages.SqlPlannerPlanGroupSqlPlanning4, expression.Location);
            }
            ValidateExpression(expression, evaluator, _subqueryTypes, outputSlots);
            foreach (var child in Children(expression))
            {
                BindSlots(child, outputSlots);
            }

            bool ContainsOutput(SqlExpression candidate)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                return outputSlots is not null && (outputSlots.ContainsKey(candidate) || Children(candidate).Any(ContainsOutput));
            }
        }
    }

    /// <summary>Matches whole keys before allocating aggregate slots, as PostgreSQL parse_clause.c:2205-2206,2815-2826 does.</summary>
    private void ReuseKeyAggregateSlots(SqlExpression key, SqlSelectExpression select,
        SqlExpressionEvaluator evaluator, Dictionary<SqlExpression, int> slots,
        IReadOnlyDictionary<SqlExpression, int>? outputSlots)
    {
        // Output aliases belong to the completed row, not this input-scope comparison.
        if (ContainsOutput(key)) { return; }
        // Only fully bound counterparts qualify. Searching syntax avoids retaining another
        // per-plan collection on the ordinary grouping path. HAVING is never a candidate.
        foreach (var column in select.Columns)
        { if (Match(column.Expression)) { return; } }
        if (HasWindows(select))
        {
            var names = NamedWindows(select);
            foreach (var window in WindowExpressions(select))
            {
                var windowKeys = WindowKeysOf(window, names);
                foreach (var candidate in windowKeys.Partition) { if (Match(candidate)) { return; } }
                foreach (var candidate in windowKeys.Order) { if (Match(candidate.Expression)) { return; } }
            }
        }
        foreach (var definition in select.Windows)
        {
            foreach (var candidate in definition.Specification.PartitionBy) { if (Match(candidate)) { return; } }
            foreach (var candidate in definition.Specification.OrderBy) { if (Match(candidate.Expression)) { return; } }
        }
        foreach (var candidate in select.OrderBy) { if (Match(candidate.Expression)) { return; } }
        for (int i = 0; i < select.DistinctOn.Count; i++) { if (Match(select.DistinctOn[i])) { return; } }

        bool Match(SqlExpression counterpart)
        {
            if (ReferenceEquals(key, counterpart) || ContainsOutput(counterpart) || !SameGroupExpression(key, counterpart, evaluator) ||
                !MapAggregateSlots(key, counterpart, false)) { return false; }
            return MapAggregateSlots(key, counterpart, true);
        }

        bool MapAggregateSlots(SqlExpression expression, SqlExpression counterpart, bool assign)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is SqlFunctionCallExpression call && IsAggregate(call))
            {
                if (!slots.TryGetValue(counterpart, out int slot)) { return false; }
                if (assign && HasVolatileAggregateInputs(call, evaluator)) { slots[expression] = slot; }
                return true;
            }
            using var first = Children(expression).GetEnumerator();
            using var second = Children(counterpart).GetEnumerator();
            while (first.MoveNext())
            {
                if (!second.MoveNext() || !MapAggregateSlots(first.Current, second.Current, assign)) { return false; }
            }
            return !second.MoveNext();
        }

        bool ContainsOutput(SqlExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            return outputSlots is not null && (outputSlots.ContainsKey(expression) || Children(expression).Any(ContainsOutput));
        }
    }

    /// <summary>Refuses aggregate reuse when any argument, FILTER or inner ordering input may be volatile.</summary>
    private static bool HasVolatileAggregateInputs(SqlFunctionCallExpression call, SqlExpressionEvaluator evaluator)
    {
        // Index the common argument/ordering lists so the new check adds no enumerator or
        // delegate allocations to ordinary COUNT(*) / SUM(column) grouping plans.
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (HasVolatileInput(call.Arguments[i], evaluator)) { return true; }
        }
        for (int i = 0; i < call.OrderBy.Count; i++)
        {
            if (HasVolatileInput(call.OrderBy[i].Expression, evaluator)) { return true; }
        }
        return call.Filter is not null && HasVolatileInput(call.Filter, evaluator);

        static bool HasVolatileInput(SqlExpression input, SqlExpressionEvaluator evaluator)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            // PostgreSQL never shares separate child-query occurrences either: by prepagg.c
            // each is a separate SubPlan, so equal() fails (planner.c:1475-1477,1880-1881;
            // prepagg.c:416). This refusal is independent of the child query's volatility.
            if (input is SqlSubqueryExpression or SqlExistsExpression or
                SqlQuantifiedComparisonExpression or SqlInExpression { Subquery: not null }) { return true; }
            if (input is SqlFunctionCallExpression functionCall &&
                evaluator.ResolveFunction(functionCall)?.Volatility == SqlFunctionVolatility.Volatile) { return true; }
            if (input is SqlLiteralExpression or SqlParameterExpression or SqlColumnReferenceExpression or SqlStarExpression) { return false; }
            foreach (var child in Children(input))
            {
                if (HasVolatileInput(child, evaluator)) { return true; }
            }
            return false;
        }
    }

    /// <summary>Recognizes a call to an aggregate of the engine's function catalog, by its name.</summary>
    private bool IsAggregate(SqlFunctionCallExpression call) => _functions.Catalog.IsAggregate(call.FunctionName);

    /// <summary>
    /// Compares expression structure after column binding. Qualified and bare
    /// references to the same column match, except within child-query bodies and
    /// window expressions, which compare by spelling; different operators never do.
    /// </summary>
    private bool SameGroupExpression(SqlExpression left, SqlExpression right, SqlExpressionEvaluator evaluator)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return SameGroupNode(left, right, evaluator)
            && Children(left).SequenceEqual(Children(right), new GroupExpressionComparer(this, evaluator));
    }

    private static bool SameGroupNode(SqlExpression left, SqlExpression right, SqlExpressionEvaluator evaluator)
    {
        return (left, right) switch
        {
            // Repeated subqueries in one scope share a group key when their complete bodies
            // match structurally. The ordinary child comparison still binds scalar operands.
            (SqlWindowExpression a, SqlWindowExpression b) => SqlPersistedExpression.AreEquivalent(a, b),
            (SqlSubqueryExpression a, SqlSubqueryExpression b) => a.IsArray == b.IsArray && SqlPersistedExpression.SameQuery(a.Select, b.Select),
            (SqlExistsExpression a, SqlExistsExpression b) => a.IsNegated == b.IsNegated && SqlPersistedExpression.SameQuery(a.Subquery, b.Subquery),
            (SqlQuantifiedComparisonExpression a, SqlQuantifiedComparisonExpression b) => a.Operator == b.Operator &&
                a.Quantifier == b.Quantifier && SqlPersistedExpression.SameQuery(a.Subquery, b.Subquery),
            (SqlColumnReferenceExpression a, SqlColumnReferenceExpression b) => SameColumn(a, b),
            (SqlLiteralExpression a, SqlLiteralExpression b) => a.LiteralType == b.LiteralType && a.Value == b.Value,
            (SqlParameterExpression a, SqlParameterExpression b) => ParameterBindings.BareName(a.ParameterName) == ParameterBindings.BareName(b.ParameterName),
            (SqlStarExpression, SqlStarExpression) => true,
            (SqlArrayExpression, SqlArrayExpression) => true,
            (SqlArraySubscriptExpression a, SqlArraySubscriptExpression b) => a.IsSlice == b.IsSlice &&
                (a.LowerBound is null) == (b.LowerBound is null) && (a.UpperBound is null) == (b.UpperBound is null),
            (SqlQuantifiedArrayComparisonExpression a, SqlQuantifiedArrayComparisonExpression b) =>
                a.Operator == b.Operator && a.Quantifier == b.Quantifier,
            // The child comparison below also requires the same number of terms.
            (SqlLogicalExpression a, SqlLogicalExpression b) => a.Operator == b.Operator,
            (SqlBinaryExpression a, SqlBinaryExpression b) => a.Operator == b.Operator,
            (SqlUnaryExpression a, SqlUnaryExpression b) => a.Operator == b.Operator,
            (SqlFunctionCallExpression a, SqlFunctionCallExpression b) => a.FunctionName.Equals(b.FunctionName, StringComparison.OrdinalIgnoreCase)
                && (a.Quantifier == SqlSetQuantifier.Distinct) == (b.Quantifier == SqlSetQuantifier.Distinct)
                && a.HasWithinGroupOrdering == b.HasWithinGroupOrdering && SqlPersistedExpression.SameJsonConstructor(a.JsonConstructor, b.JsonConstructor)
                && (a.Filter is null) == (b.Filter is null)
                && a.Arguments.Count == b.Arguments.Count && a.OrderBy.Count == b.OrderBy.Count
                && a.OrderBy.Select(key => (key.IsDescending, key.NullPlacement)).SequenceEqual(b.OrderBy.Select(key => (key.IsDescending, key.NullPlacement))),
            (SqlCollateExpression a, SqlCollateExpression b) => Collation.FromName(a.CollationName) == Collation.FromName(b.CollationName),
            (SqlCastExpression a, SqlCastExpression b) => a.TargetTypeInfo?.Type == b.TargetTypeInfo?.Type
                && a.TargetTypeInfo?.ElementType?.Type == b.TargetTypeInfo?.ElementType?.Type
                && a.TargetTypeInfo?.MaxLength == b.TargetTypeInfo?.MaxLength
                && a.TargetTypeInfo?.Precision == b.TargetTypeInfo?.Precision && a.TargetTypeInfo?.Scale == b.TargetTypeInfo?.Scale
                // A domain target is not a built-in type the parser resolved: the same domain is the same
                // name as the catalog resolves it, ignoring case and quotes.
                && (a.TargetTypeInfo is not null || SqlTypeRules.SameTypeName(a.TargetType, b.TargetType)),
            (SqlDistinctExpression a, SqlDistinctExpression b) => a.IsNegated == b.IsNegated,
            (SqlBooleanTestExpression a, SqlBooleanTestExpression b) => a.IsNegated == b.IsNegated && a.TruthValue == b.TruthValue,
            (SqlJsonFunctionExpression a, SqlJsonFunctionExpression b) => SqlPersistedExpression.SameJsonFunction(a, b),
            (SqlIsJsonExpression a, SqlIsJsonExpression b) => a.IsNegated == b.IsNegated && a.Kind == b.Kind && a.WithUniqueKeys == b.WithUniqueKeys,
            (SqlIsNullExpression a, SqlIsNullExpression b) => a.IsNegated == b.IsNegated,
            (SqlBetweenExpression a, SqlBetweenExpression b) => a.IsNegated == b.IsNegated,
            (SqlInExpression a, SqlInExpression b) => a.IsNegated == b.IsNegated &&
                SqlPersistedExpression.SameQuery(a.Subquery, b.Subquery),
            (SqlLikeExpression a, SqlLikeExpression b) => a.IsNegated == b.IsNegated && a.IsCaseInsensitive == b.IsCaseInsensitive && a.IsSimilar == b.IsSimilar,
            (SqlCaseExpression a, SqlCaseExpression b) => (a.Input is null) == (b.Input is null)
                && (a.ElseResult is null) == (b.ElseResult is null) && a.WhenClauses.Count == b.WhenClauses.Count,
            _ => false,
        };

        bool SameColumn(SqlColumnReferenceExpression a, SqlColumnReferenceExpression b)
        {
            var first = evaluator.Bind(a);
            var second = evaluator.Bind(b);
            // Derived search columns restore the query or vector around their text slot.
            if (first is SqlBoundSpecialForm { Name: "TSQUERY" or "TSVECTOR", Arguments: [SqlBoundColumn source] } search)
            {
                return second is SqlBoundSpecialForm { Arguments: [SqlBoundColumn other] } candidate
                    && search.Name == candidate.Name && source.Ordinal == other.Ordinal;
            }
            if (first is SqlBoundVirtualColumn left && second is SqlBoundVirtualColumn right)
            { return left.Ordinal == right.Ordinal; }
            return first is SqlBoundColumn x && second is SqlBoundColumn y
                ? x.Ordinal == y.Ordinal && evaluator.ColumnMetadata(a).Type.Type == evaluator.ColumnMetadata(b).Type.Type
                : first is SqlBoundOuterColumn outerA && second is SqlBoundOuterColumn outerB
                    ? outerA.Reference.Scope == outerB.Reference.Scope &&
                        ((outerA.Reference.Value, outerB.Reference.Value) switch
                        {
                            (SqlBoundVirtualColumn a1, SqlBoundVirtualColumn b1) => a1.Ordinal == b1.Ordinal,
                            (SqlBoundColumn leftColumn, SqlBoundColumn rightColumn) => leftColumn.Ordinal == rightColumn.Ordinal,
                            (SqlBoundSlot leftSlot, SqlBoundSlot rightSlot) => leftSlot.Ordinal == rightSlot.Ordinal,
                            _ => false,
                        }) && outerA.Reference.Column.Type.Type == outerB.Reference.Column.Type.Type
                    : ReferenceEquals(first, second);
        }
    }

    /// <summary>Structural equality is used for binding only, without expression hashing.</summary>
    [global::System.Diagnostics.DebuggerDisplay("GroupExpressionComparer")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanner.GroupExpressionComparer.DebugView))]
    private sealed class GroupExpressionComparer : IEqualityComparer<SqlExpression>
    {
        private readonly SqlPlanner _planner;
        private readonly SqlExpressionEvaluator _evaluator;

        /// <summary>Initializes a new instance of the <see cref="GroupExpressionComparer"/> class.</summary>
        /// <param name="planner">The planner whose structural comparison decides equality.</param>
        /// <param name="evaluator">The evaluator that binds column references during comparison.</param>
        public GroupExpressionComparer(SqlPlanner planner, SqlExpressionEvaluator evaluator)
        {
            _planner = planner;
            _evaluator = evaluator;
        }

        public bool Equals(SqlExpression? left, SqlExpression? right)
            => left is not null && right is not null && _planner.SameGroupExpression(left, right, _evaluator);
        public int GetHashCode(SqlExpression expression) => 0;

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanner.GroupExpressionComparer value)
            {
                _ = value;
            }
        }
    }

    // The compatibility rule changes only nodes that contain alternatives. Avoid
    // retyping ordinary grouped projections (and allocating aggregate type arrays).
    private static bool HasAlternativeResult(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case SqlCaseExpression: return true;
            case SqlFunctionCallExpression call:
                if (SqlStandardLibrary.IsCommonTypeForm(call.FunctionName)) { return true; }
                for (int index = 0; index < call.Arguments.Count; index++)
                { if (HasAlternativeResult(call.Arguments[index])) { return true; } }
                return false;
            case SqlCollateExpression collate: return HasAlternativeResult(collate.Operand);
            case SqlCastExpression cast: return HasAlternativeResult(cast.Operand);
            case SqlUnaryExpression unary: return HasAlternativeResult(unary.Operand);
            case SqlBinaryExpression binary: return HasAlternativeResult(binary.Left) || HasAlternativeResult(binary.Right);
            case SqlWindowExpression window: return HasAlternativeResult(window.Function);
            default: return false;
        }
    }

    /// <summary>Declares aggregate result types even when no source rows exist.</summary>
    private DatabaseType GroupExpressionType(SqlExpression expression, IReadOnlyList<SqlCatalogColumn> columns,
        SqlExpressionEvaluator evaluator, bool grouped = false)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (evaluator.IsBoundValue(expression) && (expression is not SqlFunctionCallExpression call || !IsAggregate(call)))
        { return evaluator.StaticTypeOf(expression); }
        return GroupExpressionTypeCore(expression, columns, evaluator, grouped);
    }

    private DatabaseType GroupExpressionTypeCore(SqlExpression expression, IReadOnlyList<SqlCatalogColumn> columns,
        SqlExpressionEvaluator evaluator, bool grouped) => expression switch
    {
        SqlWindowExpression window => evaluator.WindowType(window),
        SqlColumnReferenceExpression column => evaluator.ColumnMetadata(column).Type.Type,
        SqlSubqueryExpression or SqlExistsExpression or SqlQuantifiedComparisonExpression or SqlInExpression { Subquery: not null }
            when _subqueryTypes.TryGetValue(expression, out var subqueryType) => subqueryType,
        SqlCollateExpression collate => GroupExpressionType(collate.Operand, columns, evaluator, grouped),
        SqlJsonFunctionExpression json => evaluator.JsonReturning(json).Storage.Type,
        SqlArrayExpression => DatabaseType.Array,
        SqlArraySubscriptExpression subscript => evaluator.StaticTypeOf(subscript),
        SqlCastExpression cast => cast.TargetTypeInfo?.Type ?? ResolveCastTarget(cast, _functions.Types).Storage.Type,
        SqlParameterExpression parameter => GroupValueType(evaluator.Evaluate(parameter, [])),
        SqlLiteralExpression literal => literal.LiteralType switch
        {
            SqlLiteralType.Integer => DatabaseType.Int64,
            SqlLiteralType.Float => DatabaseType.Decimal,
            SqlLiteralType.String => DatabaseType.String,
            SqlLiteralType.Boolean => DatabaseType.Boolean,
            SqlLiteralType.Date => DatabaseType.Date,
            SqlLiteralType.Time => DatabaseType.Time,
            SqlLiteralType.Timestamp => DatabaseType.DateTime,
            SqlLiteralType.TimestampWithTimeZone => DatabaseType.DateTimeOffset,
            SqlLiteralType.Interval => DatabaseType.TimeSpan,
            SqlLiteralType.Binary => DatabaseType.Binary,
            _ => DatabaseType.Null,
        },
        SqlNextValueExpression => DatabaseType.Int64,
        SqlFunctionCallExpression call when SqlSequenceExecution.IsFunction(call.FunctionName) => DatabaseType.Int64,
        SqlFunctionCallExpression call when SqlStandardLibrary.IsCommonTypeForm(call.FunctionName)
            => grouped ? CommonArgumentType(call, columns, evaluator) : evaluator.StaticTypeOf(call),
        SqlFunctionCallExpression call when call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase)
            => GroupExpressionType(call.Arguments[0], columns, evaluator, grouped),
        SqlFunctionCallExpression call when SqlStandardLibrary.IsEvaluatorForm(call.FunctionName) => evaluator.StaticCallType(call),
        SqlFunctionCallExpression call when IsGrouping(call) => DatabaseType.Int32,
        SqlFunctionCallExpression call => CallResultType(call, columns, evaluator, grouped),
        SqlUnaryExpression { Operator: SqlUnaryOperator.Not } => DatabaseType.Boolean,
        // Unary plus returns its operand unchanged; only negation widens exact integers.
        SqlUnaryExpression { Operator: SqlUnaryOperator.Plus } plus => GroupExpressionType(plus.Operand, columns, evaluator, grouped),
        SqlUnaryExpression { Operator: SqlUnaryOperator.BitwiseNot or SqlUnaryOperator.QueryNot } unary => evaluator.StaticTypeOf(unary),
        SqlUnaryExpression unary => GroupExpressionType(unary.Operand, columns, evaluator, grouped) switch
        {
            DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64 => DatabaseType.Int64,
            DatabaseType.Float32 => DatabaseType.Float64,
            var type => type,
        },
        SqlBinaryExpression binary when binary.Operator is SqlBinaryOperator.Concat or SqlBinaryOperator.ArrayOverlap or SqlBinaryOperator.QueryPhrase => evaluator.StaticTypeOf(binary),
        SqlBinaryExpression binary when binary.Operator is SqlBinaryOperator.Add or SqlBinaryOperator.Subtract
            or SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo
            => SqlExpressionEvaluator.ArithmeticType(binary.Operator, GroupExpressionType(binary.Left, columns, evaluator, grouped), GroupExpressionType(binary.Right, columns, evaluator, grouped)),
        SqlBinaryExpression json when SqlJsonAccess.IsOperator(json.Operator)
            => evaluator.StaticTypeOf(json),
        SqlBinaryExpression bitwise when SqlBitwise.IsBinary(bitwise.Operator)
            => evaluator.StaticTypeOf(bitwise),
        SqlLogicalExpression or SqlBinaryExpression or SqlDistinctExpression or SqlBooleanTestExpression or SqlIsJsonExpression or SqlIsNullExpression or SqlBetweenExpression or SqlInExpression or SqlQuantifiedComparisonExpression
            or SqlQuantifiedArrayComparisonExpression or SqlLikeExpression => DatabaseType.Boolean,
        SqlCaseExpression @case => grouped ? CaseGroupType(@case, columns, evaluator) : evaluator.StaticTypeOf(@case),
        _ => DatabaseType.Null,
    };

    /// <summary>
    /// A call's declared output type: the result type of the overload it resolves to, a polymorphic
    /// result typed from the arguments' output types (<c>UPPER(name)</c> is text, <c>MAX(amount)</c>
    /// has the amount's type, <c>ABS</c> of an integer is BIGINT). A call outside the catalog keeps
    /// the type of its first argument, as before.
    /// </summary>
    private DatabaseType CallResultType(SqlFunctionCallExpression call, IReadOnlyList<SqlCatalogColumn> columns,
        SqlExpressionEvaluator evaluator, bool grouped)
    {
        if (IsAggregate(call)) { evaluator = evaluator.GroupInputScope; grouped = false; }
        var types = new DatabaseType[call.Arguments.Count];
        for (int index = 0; index < types.Length; index++)
        {
            types[index] = GroupExpressionType(call.Arguments[index], columns, evaluator, grouped && !IsAggregate(call));
        }

        SqlFunction? function;
        try
        {
            function = evaluator.ResolveFunction(call);
        }
        catch (SqlEvaluationException)
        {
            function = null;
        }

        return function is not null ? SqlFunctionResolver.ResultType(function, types)
            : types.Length > 0 ? types[0] : DatabaseType.Null;
    }

    // CASE and COALESCE fold their alternatives in loops, not LINQ chains. A chain adds an
    // iterator, an aggregate and a lambda frame per nesting level, and a closure on every call,
    // so this walk ran out of stack before the parser on a statement the parser had read
    // (SqlExpressionDepthExecutionTests: the parser limits how deeply a statement nests).

    /// <summary>Finds the common type of a CASE's results: its clauses in order, then its ELSE.</summary>
    private DatabaseType CaseGroupType(SqlCaseExpression @case, IReadOnlyList<SqlCatalogColumn> columns,
        SqlExpressionEvaluator evaluator)
    {
        var resolved = evaluator.StaticTypeOf(@case);
        // The ELSE is typed before the clauses, as the chain this replaces did, so a failure in
        // either surfaces in the same order.
        DatabaseType elseType = @case.ElseResult is null ? DatabaseType.Null : GroupAlternativeType(@case.ElseResult, columns, evaluator, resolved);
        DatabaseType type = DatabaseType.Null;
        IReadOnlyList<SqlWhenClause> clauses = @case.WhenClauses;
        for (int index = 0; index < clauses.Count; index++)
        {
            type = CommonGroupType(type, GroupAlternativeType(clauses[index].Result, columns, evaluator, resolved));
        }

        return CommonGroupType(type, elseType);
    }

    /// <summary>Finds the common type of the arguments in order.</summary>
    private DatabaseType CommonArgumentType(SqlFunctionCallExpression call, IReadOnlyList<SqlCatalogColumn> columns,
        SqlExpressionEvaluator evaluator)
    {
        var resolved = evaluator.StaticTypeOf(call);
        var arguments = call.Arguments;
        DatabaseType type = DatabaseType.Null;
        for (int index = 0; index < arguments.Count; index++)
        {
            type = CommonGroupType(type, GroupAlternativeType(arguments[index], columns, evaluator, resolved));
        }

        return type;
    }

    private DatabaseType GroupAlternativeType(SqlExpression expression, IReadOnlyList<SqlCatalogColumn> columns, SqlExpressionEvaluator evaluator, DatabaseType resolved)
    {
        if (evaluator.IsBoundValue(expression)) { return GroupExpressionType(expression, columns, evaluator, grouped: true); }
        while (expression is SqlCollateExpression collate) { expression = collate.Operand; }
        return expression is SqlLiteralExpression { LiteralType: SqlLiteralType.String } && resolved is not (DatabaseType.String or DatabaseType.Character)
            ? DatabaseType.Null : GroupExpressionType(expression, columns, evaluator, grouped: true);
    }

    /// <summary>Finds the numeric common type of alternative scalar results.</summary>
    private static DatabaseType CommonGroupType(DatabaseType left, DatabaseType right)
    {
        if (left == DatabaseType.Null || left == right) { return right; }
        if (right == DatabaseType.Null) { return left; }
        if (left is DatabaseType.Character or DatabaseType.String && right is DatabaseType.Character or DatabaseType.String) { return DatabaseType.String; }
        if (SqlTemporalArithmetic.IsCalendar(left) && SqlTemporalArithmetic.IsCalendar(right)) { return SqlTemporalArithmetic.CommonCalendarType(left, right); }
        static int Rank(DatabaseType type) => type switch
        {
            DatabaseType.Int8 => 1, DatabaseType.Int16 => 2, DatabaseType.Int32 => 3, DatabaseType.Int64 => 4,
            DatabaseType.Float32 => 5, DatabaseType.Float64 => 6, DatabaseType.Decimal => 7, _ => 0,
        };
        int a = Rank(left), b = Rank(right);
        if (a > 0 && b > 0)
        {
            return a >= b ? left : right;
        }
        throw new SqlPlanningException("CS05017", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlPlannerCommonGroupTypeSqlPlanning, left, right));
    }

    /// <summary>Preserves parameter type metadata without reflection.</summary>
    internal static DatabaseType GroupValueType(object? value) => value switch
    {
        SqlArray => DatabaseType.Array,
        sbyte => DatabaseType.Int8, short => DatabaseType.Int16, int => DatabaseType.Int32, long => DatabaseType.Int64,
        float => DatabaseType.Float32, double => DatabaseType.Float64, decimal => DatabaseType.Decimal,
        string or SqlEnumValue => DatabaseType.String, bool => DatabaseType.Boolean, byte[] => DatabaseType.Binary,
        DateOnly => DatabaseType.Date, TimeOnly => DatabaseType.Time, DateTime => DatabaseType.DateTime,
        DateTimeOffset => DatabaseType.DateTimeOffset, TimeSpan => DatabaseType.TimeSpan, Guid => DatabaseType.Guid,
        _ => DatabaseType.Null,
    };
}
