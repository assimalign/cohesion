using System;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    /// <summary>
    /// Checks every function call in the statement, in every expression position, before binding
    /// reads the catalog or execution reads a row. A name the engine's function catalog does not hold
    /// is unknown (#1068) unless it is an evaluator form or the SQL dialect declares it. Recognized
    /// ranking, navigation and value functions bind in their own window stage and require <c>OVER</c>.
    /// a call whose argument count, or <c>*</c>, no overload
    /// of its function accepts fails with <c>CS01006</c> (#1189): <c>ABS(1, 2)</c>, <c>UPPER()</c>,
    /// <c>COALESCE()</c>, <c>COUNT(a, b)</c>, <c>SUM(*)</c>. The evaluator used to find an unknown name
    /// per row, and to evaluate a call's argument only when it had exactly one, so a wrong-arity call
    /// returned NULL and a CHECK built on one never fired. The overload a call executes is chosen by
    /// its arguments' types once a scope types them (<c>ValidateExpression</c>, binding).
    /// </summary>
    /// <remarks>
    /// A call's arguments are checked before the call itself, as PostgreSQL's parse analysis does
    /// (<c>transformFuncCall</c> transforms the arguments, then <c>ParseFuncOrColumn</c> resolves the
    /// function, in <c>src/backend/parser/parse_expr.c</c>), so in <c>FOO(ABS())</c> the inner call's
    /// error is the one reported. The catalog is the engine's, so a function an application
    /// registered is as known as a built-in (phase E2).
    /// </remarks>
    /// <param name="statement">The statement about to be planned.</param>
    /// <param name="allowNextValue">Whether this query may supply per-row NEXT VALUE FOR outputs.</param>
    /// <param name="outer">Enclosing expression and subquery levels leading to this query.</param>
    /// <exception cref="DatabaseException">The statement calls an unknown function.</exception>
    /// <exception cref="SqlEvaluationException">
    /// The statement calls a function with a number of arguments no overload accepts (<c>CS01006</c>).
    /// </exception>
    private void ValidateFunctionCalls(SqlQueryExpression statement, bool allowNextValue = true, SqlFunctionNesting outer = default)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (statement.CommandType is SqlQueryCommandType.Create or SqlQueryCommandType.Alter && statement is not SqlCreateTableAsExpression)
        { SqlSequenceExecution.RefusePersistedStatement(statement); }
        switch (statement)
        {
            case SqlSetOperationExpression set:
                var pending = new System.Collections.Generic.Stack<(SqlQueryBodyExpression Query, bool Visited)>();
                int setDepth = 0;
                pending.Push((set, false));
                while (pending.TryPop(out var item))
                {
                    if (item.Query is SqlSetOperationExpression operation)
                    {
                        if (!item.Visited)
                        {
                            setDepth++;
                            pending.Push((operation, true));
                            pending.Push((operation.Right, false));
                            pending.Push((operation.Left, false));
                            continue;
                        }
                        var tail = outer.Descend(--setDepth);
                        foreach (var order in operation.OrderBy) { ValidateFunctionCalls(order.Expression, allowNextValue: false, outer: tail); }
                        ValidateFunctionCalls(operation.Limit, allowNextValue: false, outer: tail);
                        ValidateFunctionCalls(operation.Offset, allowNextValue: false, outer: tail);
                    }
                    else { ValidateFunctionCalls((SqlQueryExpression)item.Query, allowNextValue, outer.Descend(setDepth)); }
                }
                break;
            case SqlSelectExpression select:
                ValidateFunctionCalls(select, allowNextValue, outer);
                break;
            case SqlInsertExpression insert:
                if (insert.OnConflict is { } conflict)
                {
                    foreach (var assignment in conflict.Assignments) { ValidateFunctionCalls(assignment.Value); }
                    ValidateFunctionCalls(conflict.Where, allowNextValue: false);
                }
                if (insert.Returning is not null)
                {
                    foreach (var column in insert.Returning) { ValidateFunctionCalls(column.Expression, allowNextValue: false); }
                }
                if (insert.Values is not null)
                {
                    foreach (var row in insert.Values)
                    {
                        foreach (var value in row)
                        {
                            ValidateFunctionCalls(value, dmlValue: true);
                        }
                    }
                }
                if (insert.SelectSource is not null)
                {
                    ValidateFunctionCalls(insert.SelectSource);
                }
                break;
            case SqlMergeExpression merge:
                ValidateSourceFunctionCalls([merge.Source]);
                ValidateFunctionCalls(merge.Condition, allowNextValue: false);
                foreach (var action in merge.Actions)
                {
                    ValidateFunctionCalls(action.Condition, allowNextValue: false);
                    foreach (var assignment in action.Assignments) { ValidateFunctionCalls(assignment.Value); }
                    foreach (var value in action.Values ?? []) { ValidateFunctionCalls(value); }
                }
                foreach (var column in merge.Returning ?? []) { ValidateFunctionCalls(column.Expression, allowNextValue: false); }
                break;
            case SqlUpdateExpression update:
                ValidateSourceFunctionCalls(update.From);
                if (update.Returning is not null)
                {
                    foreach (var column in update.Returning) { ValidateFunctionCalls(column.Expression, allowNextValue: false); }
                }
                foreach (var assignment in update.Assignments)
                {
                    ValidateFunctionCalls(assignment.Value, dmlValue: true);
                }
                ValidateFunctionCalls(update.Where, allowNextValue: false);
                break;
            case SqlDeleteExpression delete:
                ValidateSourceFunctionCalls(delete.Using);
                if (delete.Returning is not null)
                {
                    foreach (var column in delete.Returning) { ValidateFunctionCalls(column.Expression, allowNextValue: false); }
                }
                ValidateFunctionCalls(delete.Where, allowNextValue: false);
                break;
            case SqlCreateTableExpression create:
                foreach (var column in create.Columns)
                {
                    ValidateFunctionCalls(column.DefaultValue);
                }
                foreach (var constraint in create.Constraints)
                {
                    ValidateFunctionCalls(constraint.CheckExpression);
                }
                break;
            case SqlCreateTableAsExpression create:
                // Existing-table IF NOT EXISTS is resolved before binding its query.
                if (!create.IfNotExists || !_catalog.TryGetTable(create.Table.SchemaName ?? DefaultSchema, create.Table.TableName, out _))
                { ValidateFunctionCalls(create.Query); }
                break;
            case SqlAlterTableExpression { Action: SqlAlterSetDefaultAction change }:
                ValidateFunctionCalls(change.DefaultValue);
                break;
            case SqlAlterTableExpression { Action: SqlAlterAddColumnAction add }:
                ValidateFunctionCalls(add.Column.DefaultValue);
                foreach (var constraint in add.Column.Constraints)
                {
                    ValidateFunctionCalls(constraint.CheckExpression);
                }
                break;
            case SqlAlterTableExpression { Action: SqlAlterAddConstraintAction add }:
                ValidateFunctionCalls(add.Constraint.CheckExpression);
                break;
        }
    }

    private void ValidateSourceFunctionCalls(System.Collections.Generic.IReadOnlyList<SqlFromItem> sources, SqlFunctionNesting outer = default)
    {
        for (int i = 0; i < sources.Count; i++)
        {
            ValidateRelationFunctionCalls(sources[i].Table, outer);
            foreach (var join in sources[i].Joins)
            {
                ValidateRelationFunctionCalls(join.Table, outer);
                ValidateFunctionCalls(join.Condition, allowNextValue: false, outer: outer);
            }
        }
    }

    private void ValidateRelationFunctionCalls(SqlRelationReference relation, SqlFunctionNesting outer)
    {
        if (relation is SqlDerivedTableReference derived) { ValidateFunctionCalls(derived.Query, allowNextValue: false, outer: outer.Subquery()); }
        else if (relation is SqlTableFunctionReference function)
        {
            ValidateCallModifiers(function.Call, _functions.Catalog);
            foreach (var argument in function.Call.Arguments)
            { ValidateFunctionCalls(argument, allowNextValue: false, outer: outer.Descend()); }
            if (function.JsonTable is null && !SqlTableFunctions.IsRegistered(function.Call.FunctionName)) { outer.Descend().Record(function.Call, this); }
        }
        else if (relation is SqlValuesReference values)
        {
            foreach (var row in values.Rows)
            { foreach (var value in row) { ValidateFunctionCalls(value, allowNextValue: false, outer: outer.Descend()); } }
        }
        else if (relation is SqlJoinedTableReference group)
        {
            var pending = new System.Collections.Generic.Stack<(SqlFromItem Item, int Next, SqlFunctionNesting Scope)>();
            pending.Push((group.Item, -1, outer.Descend()));
            while (pending.TryPop(out var visit))
            {
                var (item, next, scope) = visit;
                if (next > 0) { ValidateFunctionCalls(item.Joins[next - 1].Condition, allowNextValue: false, outer: scope); }
                if (next == item.Joins.Count) { continue; }
                var child = next < 0 ? item.Table : item.Joins[next].Table;
                pending.Push((item, next + 1, scope));
                if (child is SqlJoinedTableReference nested) { pending.Push((nested.Item, -1, scope.Descend())); }
                else { ValidateRelationFunctionCalls(child, scope); }
            }
        }
    }

    private void ValidateFunctionCalls(SqlSelectExpression select, bool allowNextValue, SqlFunctionNesting outer)
    {
        foreach (var column in select.Columns) { ValidateFunctionCalls(column.Expression, allowNextValue, allowWindows: true, outer: outer); }
        foreach (var window in select.Windows)
        {
            ValidateFrameAggregateScope(window.Specification.Frame);
            ValidateFunctionCalls(window.Specification.Frame?.Start.Offset, allowNextValue: false, outer: outer);
            ValidateFunctionCalls(window.Specification.Frame?.End.Offset, allowNextValue: false, outer: outer);
            foreach (var key in window.Specification.PartitionBy) { ValidateFunctionCalls(key, allowNextValue: false, outer: outer); }
            foreach (var key in window.Specification.OrderBy) { ValidateFunctionCalls(key.Expression, allowNextValue: false, outer: outer); }
        }
        ValidateSourceFunctionCalls(select.From, outer);
        ValidateFunctionCalls(select.Where, allowNextValue: false, outer: outer);
        foreach (var key in select.GroupBy) { ValidateFunctionCalls(key, allowNextValue: false, outer: outer); }
        ValidateFunctionCalls(select.Having, allowNextValue: false, outer: outer);
        for (int i = 0; i < select.DistinctOn.Count; i++) { ValidateFunctionCalls(select.DistinctOn[i], allowNextValue: false, allowWindows: true, outer: outer); }
        foreach (var order in select.OrderBy) { ValidateFunctionCalls(order.Expression, allowNextValue: false, allowWindows: true, outer: outer); }
        ValidateFunctionCalls(select.Limit, allowNextValue: false, outer: outer);
        ValidateFunctionCalls(select.Offset, allowNextValue: false, outer: outer);
    }

    private void RecordSequenceUsage(SqlExpression? expression)
    {
        SqlExpression? operand;
        if (expression is SqlNextValueExpression next)
        { (SequenceUsage ??= new()).Names.Add(SqlSequenceExecution.Name(next.Sequence)); return; }
        if (expression is SqlCastExpression cast && cast.TargetType.Equals("REGCLASS", StringComparison.OrdinalIgnoreCase)) { operand = cast.Operand; }
        else if (expression is SqlFunctionCallExpression call && SqlSequenceExecution.IsFunction(call.FunctionName))
        {
            var usage = SequenceUsage ??= new();
            if (call.FunctionName.Equals("LASTVAL", StringComparison.OrdinalIgnoreCase)) { usage.Names.Add(SqlSequenceUsage.LastValue); return; }
            operand = call.Arguments.Count > 0 ? call.Arguments[0] : null;
        }
        else { return; }
        var names = SequenceUsage ??= new();
        while (operand is SqlCastExpression reference && reference.TargetType.Equals("REGCLASS", StringComparison.OrdinalIgnoreCase)) { operand = reference.Operand; }
        if (operand is SqlLiteralExpression or SqlParameterExpression)
        {
            var bound = ScopelessEvaluator.Bind(operand);
            if (bound is SqlBoundConstant constant) { names.Names.Add(constant.Value); return; }
            if (bound is SqlBoundParameter parameter) { names.Names.Add(parameter.Value); return; }
        }
        names.DynamicNames = true;
    }

    private void ValidateFunctionCalls(SqlExpression? expression, bool allowNextValue = true, bool allowWindows = false, bool dmlValue = false,
        SqlFunctionNesting outer = default)
    {
        if (!allowNextValue && expression is SqlNextValueExpression)
        { throw new SqlPlanningException("CS03076", ErrorMessages.SequencePositionUnsupported, expression.Location); }
        if (expression is SqlWindowExpression window)
        {
            if (!allowWindows) { throw new SqlPlanningException("CS05076", ErrorMessages.WindowPlacement, expression.Location); }
            if (AnyChild(window, ContainsWindow)) { throw new SqlPlanningException("CS05077", ErrorMessages.WindowNested, expression.Location); }
            if (window.Function.Filter is { } filter && IsAggregate(window.Function))
            {
                // Only FILTER excludes grouped inputs. Child queries resolve their own call levels.
                if (ContainsGrouping(filter))
                { throw new SqlPlanningException("CS05074", ErrorMessages.GroupingPlacement, filter.Location); }
                if (ContainsAggregate(filter))
                { throw new SqlPlanningException("CS05073", ErrorMessages.FilterContainsAggregate, filter.Location); }
            }
            ValidateFrameAggregateScope(window.Specification?.Frame);
        }
        if (expression is SqlFunctionCallExpression bare && IsWindowFunction(bare.FunctionName))
        { throw new SqlPlanningException("CS05076", string.Format(CultureInfo.CurrentCulture, ErrorMessages.WindowRequiresOver, bare.FunctionName), expression.Location); }
        RecordSequenceUsage(expression);
        _containsLike |= expression is SqlLikeExpression;
        if (expression is SqlLikeExpression { IsSimilar: true } or SqlSubqueryExpression { IsArray: true } or SqlArraySubscriptExpression ||
            expression is SqlBinaryExpression binary && (SqlBoundRegex.IsOperator(binary.Operator) ||
                SqlJsonbOperators.IsContainmentOrExistence(binary.Operator) || binary.Operator == SqlBinaryOperator.DoubleAmpersand) ||
            expression is SqlFunctionCallExpression arrayCall && SqlArrayFunction.IsName(arrayCall.FunctionName))
        { _containsJsonPath = true; }
        if (expression is SqlJsonFunctionExpression json)
        { _containsJsonPath = true; SqlExpressionEvaluator.BindJsonPath(json, _parameters); }
        // Subqueries recurse through here as well as children (#1151).
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case null:
                return;
            // Children treats a query body as opaque; its own clauses are checked here.
            case SqlSubqueryExpression scalar:
                if (dmlValue) { (_queryScopes ??= new()).HasDmlValueSubquery = true; }
                ValidateFunctionCalls(scalar.Select, allowNextValue: false, outer: outer.Subquery());
                break;
            case SqlExistsExpression exists:
                ValidateFunctionCalls(exists.Subquery, allowNextValue: false, outer: outer.Subquery());
                break;
            case SqlInExpression { Subquery: not null } membership:
                ValidateFunctionCalls(membership.Subquery, allowNextValue: false, outer: outer.Subquery());
                break;
            case SqlQuantifiedComparisonExpression quantified:
                ValidateFunctionCalls(quantified.Subquery, allowNextValue: false, outer: outer.Subquery());
                break;
        }

        int position = 0;
        foreach (var child in Children(expression))
        {
            ValidateFunctionCalls(child, allowNextValue && expression is not (SqlCaseExpression or SqlWindowExpression) &&
                !(expression is SqlFunctionCallExpression parent && (ReferenceEquals(parent.Filter, child) ||
                _functions.Catalog.IsAggregate(parent.FunctionName) || parent.FunctionName.Equals("COALESCE", StringComparison.OrdinalIgnoreCase) ||
                parent.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase))),
                allowWindows && expression is not SqlWindowExpression && !(expression is SqlFunctionCallExpression aggregate && IsAggregate(aggregate)),
                dmlValue, outer.ChildPath(expression, position++));
        }

        if (expression is SqlFunctionCallExpression call)
        {
            if (_functions.ViewCalls?.ContainsKey(call) != true)
            {
                if (IsGrouping(call)) { (_queryScopes ??= new()).HasGroupingCalls = true; }
                CheckCall(call, _functions.Catalog);
            }
            if (_functions.Catalog.HasApplicationFunctions && _functions.Catalog.TryGetOverloads(call.FunctionName, out var overloads))
            {
                foreach (var candidate in overloads)
                {
                    if (candidate is not SqlExpressionFunction) { continue; }
                    outer.Descend().Record(call, this);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Checks the calls in a generated expression for unknown names and unsupported arities
    /// (<c>CS01006</c>) before persisting the definition.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="catalog">The engine's function catalog.</param>
    /// <exception cref="DatabaseException">The expression calls an unknown function.</exception>
    /// <exception cref="SqlEvaluationException">A call's argument count matches no overload (<c>CS01006</c>).</exception>
    internal static void ValidateDeclaredCalls(SqlExpression expression, SqlFunctionCatalog catalog)
    {
        if (expression is SqlWindowExpression)
        { throw new SqlPlanningException("CS05076", ErrorMessages.WindowPlacement, expression.Location); }
        SqlSequenceExecution.RefusePersisted(expression);
        ValidateDeclaredCallsCore(expression, catalog);
    }

    private static void ValidateDeclaredCallsCore(SqlExpression expression, SqlFunctionCatalog catalog)
    {
        if (expression is SqlSubqueryExpression or SqlExistsExpression or SqlQuantifiedComparisonExpression or SqlInExpression { Subquery: not null })
        {
            throw new SqlPlanningException("CS01075", ErrorMessages.CheckSubquery, expression.Location);
        }
        if (expression is SqlWindowExpression)
        { throw new SqlPlanningException("CS05076", ErrorMessages.WindowPlacement, expression.Location); }
        RuntimeHelpers.EnsureSufficientExecutionStack();
        foreach (var child in Children(expression))
        {
            ValidateDeclaredCallsCore(child, catalog);
        }

        if (expression is SqlFunctionCallExpression call)
        {
            if (!SqlStandardLibrary.IsEvaluatorForm(call.FunctionName) && !catalog.TryGetOverloads(call.FunctionName, out _) &&
                !SqlStandardLibrary.IsDeclaredName(call.FunctionName))
            {
                if (call.FunctionName.Equals("ENUM_RANGE", StringComparison.OrdinalIgnoreCase))
                { throw new SqlPlanningException("CK00001", ErrorMessages.EnumRangeUnsupported, call.Location); }
                // The likeliest cause in a declared schema: the function was not registered on this engine.
                throw new SqlPlanningException("CS01016",
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ValidateDeclaredCallsSqlPlanning, call.FunctionName), call.Location);
            }

            CheckCall(call, catalog);
        }
    }

    /// <summary>Checks one call's name and argument count against the engine's function catalog.</summary>
    /// <param name="call">The call.</param>
    /// <param name="catalog">The engine's function catalog.</param>
    /// <exception cref="DatabaseException">The name is unknown.</exception>
    /// <exception cref="SqlEvaluationException">No overload accepts the call's argument count (<c>CS01006</c>).</exception>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckCall(SqlFunctionCallExpression call, SqlFunctionCatalog catalog)
    {
        try
        {
            CheckCallCore(call, catalog);
        }
        catch (SqlEvaluationException exception) when (exception.Diagnostics[0].Start is null && call.Location is not null)
        {
            throw exception.At(call.Location);
        }
    }

    internal static void ValidateCallModifiers(SqlFunctionCallExpression call, SqlFunctionCatalog catalog)
    {
        if (call.Filter is not null && !catalog.IsAggregate(call.FunctionName))
        {
            throw new SqlPlanningException("CS05072", ErrorMessages.FilterRequiresAggregate, call.Location);
        }
        if ((call.Quantifier != SqlSetQuantifier.Default || call.OrderBy.Count > 0) && !catalog.IsAggregate(call.FunctionName))
        {
            throw new SqlPlanningException("CS05032", string.Format(CultureInfo.CurrentCulture, ErrorMessages.AggregateModifiersOnScalar, call.FunctionName), call.Location);
        }
    }

    private static void CheckCallCore(SqlFunctionCallExpression call, SqlFunctionCatalog catalog)
    {
        // An application or stored scalar overload keeps its expression spelling.
        // Only the FROM namespace belongs to the built-in table registry.
        if (SqlTableFunctions.IsRegistered(call.FunctionName) && !catalog.TryGetOverloads(call.FunctionName, out _))
        { throw new SqlPlanningException("CS01094", ErrorMessages.TableFunctionScalar, call.Location); }
        if (IsGrouping(call))
        {
            if (call.Arguments.Count is < 1 or > 31 || call.Arguments.Exists(argument => argument is SqlStarExpression))
            { throw new SqlPlanningException("CS01063", ErrorMessages.GroupingArity, call.Location); }
            ValidateCallModifiers(call, catalog);
            return;
        }
        if (IsMergeAction(call))
        {
            if (call.Filter is not null)
            { throw new SqlPlanningException("CS05072", ErrorMessages.FilterRequiresAggregate, call.Location); }
            if (call.Arguments.Count != 0 || call.Quantifier != SqlSetQuantifier.Default || call.OrderBy.Count != 0)
            { throw new SqlPlanningException("CS01006", ErrorMessages.MergeActionArity, call.Location); }
            return;
        }
        if (SqlStandardLibrary.IsEvaluatorForm(call.FunctionName))
        {
            SqlExpressionEvaluator.CheckEvaluatorForm(call);
        }
        else if (catalog.TryGetOverloads(call.FunctionName, out var overloads))
        {
            SqlFunctionResolver.CheckArity(call.FunctionName, overloads, call.Arguments);
            if (overloads[0] is SqlJsonScalarFunction jsonScalar && SqlFunctionResolver.AcceptsShape(jsonScalar, call.Arguments))
            { jsonScalar.Constructor.CheckCall(call); }
            if (overloads[0] is SqlJsonAggregateFunction jsonAggregate && SqlFunctionResolver.AcceptsShape(jsonAggregate, call.Arguments))
            { jsonAggregate.Constructor.CheckCall(call); }
        }
        else if (call.FunctionName.Equals("ENUM_RANGE", StringComparison.OrdinalIgnoreCase))
        {
            throw new SqlPlanningException("CK00001", ErrorMessages.EnumRangeUnsupported, call.Location);
        }
        else if (!SqlStandardLibrary.IsDeclaredName(call.FunctionName))
        {
            throw new SqlPlanningException("CS01016", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlPlannerCheckCallCoreSqlPlanning, call.FunctionName), call.Location);
        }
        ValidateCallModifiers(call, catalog);
    }
}
