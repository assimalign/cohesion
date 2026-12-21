using System;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    // The scalar arithmetic evaluator carries integer intermediates in Int64.
    // Overload resolution at a row source still sees the declared integer width.
    internal DatabaseType TableArgumentType(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        // A scalar SELECT exposes the engine's widened projection. For a
        // literal calculation we can recover the width without resolving any
        // of the SELECT's private column bindings in the caller.
        if (expression is SqlSubqueryExpression { IsArray: false, Select: SqlSelectExpression { Columns: [{ Expression: { } result }] } } &&
            IsIntegerCalculation(result)) { return DatabaseType.Int32; }
        if (TrySignedIntegerLiteral(expression, out _)) { return DatabaseType.Int32; }
        if (expression is SqlUnaryExpression { Operator: SqlUnaryOperator.Negate or SqlUnaryOperator.Plus } unary)
        { return TableArgumentType(unary.Operand); }
        if (expression is SqlBinaryExpression { Operator: SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or
            SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo } binary)
        {
            var left = TableArgumentType(binary.Left);
            var right = TableArgumentType(binary.Right);
            if (left is DatabaseType.Null or DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 &&
                right is DatabaseType.Null or DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 &&
                (left != DatabaseType.Null || right != DatabaseType.Null))
            { return DatabaseType.Int32; }
            return ArithmeticType(binary.Operator, left, right);
        }
        return StaticTypeOf(expression);
    }

    private bool IsIntegerCalculation(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return expression switch
        {
            SqlLiteralExpression => StaticTypeOf(expression) == DatabaseType.Int32,
            SqlUnaryExpression { Operator: SqlUnaryOperator.Plus or SqlUnaryOperator.Negate } unary =>
                TrySignedIntegerLiteral(expression, out _) || IsIntegerCalculation(unary.Operand),
            SqlBinaryExpression { Operator: SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or
                SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo } binary =>
                IsIntegerCalculation(binary.Left) && IsIntegerCalculation(binary.Right),
            _ => false,
        };
    }

    internal SqlExpressionFunction ResolveTableFunction(SqlFunctionCallExpression call)
    {
        if (!TryGetCallOverloads(call, out var overloads))
        {
            throw new SqlPlanningException("CS01016", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.SqlPlannerCheckCallCoreSqlPlanning, call.FunctionName), call.Location);
        }

        var arguments = call.Arguments;
        SqlFunctionResolver.CheckArity(call.FunctionName, overloads, arguments);
        var types = new DatabaseType[arguments.Count];
        for (int i = 0; i < types.Length; i++)
        {
            types[i] = arguments[i] is SqlLiteralExpression { LiteralType: SqlLiteralType.String }
                ? DatabaseType.Null : TableArgumentType(arguments[i]);
        }
        if (overloads.Length > 1 && Array.IndexOf(types, DatabaseType.Null) >= 0)
        { SqlFunctionResolver.PreferStringInputs(overloads, arguments, types, this); }

        if (SqlFunctionResolver.Choose(call.FunctionName, overloads, arguments, types, this)
            is not SqlExpressionFunction { ResultSet: not null } function)
        {
            throw new SqlPlanningException("CK00001", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.TableFunctionRequired, call.FunctionName), call.Location);
        }
        if (function.BindingFailure is { } failure) { failure.Raise(); }
        if (function.Unresolved is { } reason)
        { throw new SqlPlanningException(SqlEvaluationException.UnregisteredFunctionCode, reason, call.Location); }
        if (function.Query is null)
        {
            // The pending signature is visible during declaration to diagnose recursion.
            throw SqlDefinitionBinder.Refuse(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.BinderDeclareFunctionSqlPlanning2, call.FunctionName), call.Location);
        }
        RecordViewCall(call, function, from: true);
        return function;
    }
}
