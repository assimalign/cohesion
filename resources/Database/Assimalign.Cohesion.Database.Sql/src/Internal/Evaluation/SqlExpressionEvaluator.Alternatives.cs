using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    // One common result type at each CASE, COALESCE, GREATEST or LEAST boundary, including skipped
    // alternatives. CASE considers ELSE first, as PostgreSQL does.
    // PostgreSQL parse_expr.c:1742-1763,2244-2255; parse_coerce.c:1357-1456.
    private DatabaseType AlternativeResultType(SqlExpression expression, bool alternative = false, Dictionary<SqlExpression, DatabaseType>? types = null, bool jsonPosition = false)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (alternative && !jsonPosition && HasUnresolvedResult(expression)) { throw UnresolvedAlternative(expression); }
        if (IsBoundValue(expression))
        {
            var boundType = StaticTypeOf(expression);
            ValidateAlternativeSource(expression, boundType, jsonPosition, _typing?.SlotScope ?? this);
            return boundType;
        }
        if (expression is SqlCollateExpression collate) { return AlternativeResultType(collate.Operand, alternative, types, jsonPosition); }
        if (alternative && expression is SqlLiteralExpression { LiteralType: SqlLiteralType.String or SqlLiteralType.Null }) { return DatabaseType.Null; }
        var type = types is not null && types.TryGetValue(expression, out var known)
            ? known : AlternativeResultTypeCore(expression, types, jsonPosition);
        if (types is not null) { types[expression] = type; }
        return type;
    }

    private DatabaseType AlternativeResultTypeCore(SqlExpression expression, Dictionary<SqlExpression, DatabaseType>? types, bool jsonPosition)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            // Resolve an alternative's operator before combining result categories.
            // An invalid bitwise operand retains its own CS02077 diagnostic.
            case SqlUnaryExpression { Operator: SqlUnaryOperator.BitwiseNot } bitwiseNot:
                return ValidateBitwiseOperand(bitwiseNot.Operand, "~");
            case SqlBinaryExpression bitwise when SqlBitwise.IsBinary(bitwise.Operator):
                return SqlBitwise.ResultType(bitwise.Operator, ValidateBitwiseOperand(bitwise.Left, SqlBitwise.Text(bitwise.Operator)),
                    ValidateBitwiseOperand(bitwise.Right, SqlBitwise.Text(bitwise.Operator), SqlBitwise.IsShift(bitwise.Operator)));
            case SqlCaseExpression conditional:
                var type = conditional.ElseResult is null ? DatabaseType.Null : AlternativeResultType(conditional.ElseResult, alternative: true, types, jsonPosition);
                foreach (var clause in conditional.WhenClauses) { type = Common(type, AlternativeResultType(clause.Result, alternative: true, types, jsonPosition), clause.Result); }
                return type == DatabaseType.Null ? DatabaseType.String : type;
            case SqlFunctionCallExpression call when SqlStandardLibrary.IsCommonTypeForm(call.FunctionName):
                var common = DatabaseType.Null;
                foreach (var argument in call.Arguments) { common = Common(common, AlternativeResultType(argument, alternative: true, types, jsonPosition), argument); }
                return common == DatabaseType.Null ? DatabaseType.String : common;
            case SqlFunctionCallExpression call when call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count > 0:
                return AlternativeResultType(call.Arguments[0], types: types, jsonPosition: jsonPosition);
            case SqlParameterExpression parameter when TryGetParameterValue(parameter, out var value)
                && value is not null && ValueTypeOf(value) == DatabaseType.Null:
                if (jsonPosition) { throw SqlJsonAccess.Signature(expression.Location); }
                throw UnresolvedAlternative(expression);
        }
        var result = TrySignedIntegerLiteral(expression, out _) ? DatabaseType.Int32 : StaticTypeOf(expression);
        ValidateAlternativeSource(expression, result, jsonPosition, this);
        return result;
    }

    // VALUES resolves a whole column at once. In particular, an unknown
    // prefix must not turn into text before a later typed cell is seen.
    internal DatabaseType CombineRowType(DatabaseType previous, SqlExpression cell)
    {
        var type = AlternativeResultType(cell, alternative: true);
        if (type == DatabaseType.Int64) { type = TableArgumentType(cell); }
        return Common(previous, type, cell);
    }

    internal SqlBoundExpression BindRowValue(SqlExpression cell, DatabaseType target, out SqlCollationCandidate collation,
        DatabaseTypeInfo? arrayElement = null)
    {
        var types = new Dictionary<SqlExpression, DatabaseType>();
        var value = BindAlternativeOperand(cell, out collation, false, types);
        // Integer arithmetic uses a wider intermediate in the evaluator. Restore
        // the PostgreSQL operand width before passing it to the range cursor.
        if (target == DatabaseType.Int32 && StaticTypeOf(cell) == DatabaseType.Int64 &&
            !TrySignedIntegerLiteral(cell, out _) && TableArgumentType(cell) == DatabaseType.Int32)
        {
            var integer = SqlType.ForStorage(new DatabaseTypeInfo(target));
            return new SqlBoundCast(value, integer.Name, integer, _functions.Types.ResolveCasts(null, integer),
                _functions.Database, _defaultCollation, cell.Location, DatabaseType.Int64, assignment: true);
        }
        return CoerceAlternative(cell, value, target, types, element: value is SqlBoundConstant { Value: string, FoldedFrom: null } ? arrayElement : null);
    }

    private static DatabaseType Common(DatabaseType first, DatabaseType next, SqlExpression syntax)
    {
        if (first == DatabaseType.Null) { return next; }
        if (next == DatabaseType.Null || first == next) { return first; }
        if (first is DatabaseType.String or DatabaseType.Character && next is DatabaseType.String or DatabaseType.Character
            || SqlTemporalArithmetic.IsCalendar(first) && SqlTemporalArithmetic.IsCalendar(next)) { return AlternativeType(first, next); }
        if (SqlFunctionResolver.IsNumeric(first) && SqlFunctionResolver.IsNumeric(next)) { return ScalarNumericAlternative(first, next); }
        // JSON and JSONB have no implicit conversion, even though both are user types.
        throw new SqlPlanningException("CS02080", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.AlternativesMismatch, SqlType.NameOf(first), SqlType.NameOf(next)), syntax.Location);
    }

    // The SQL type and the presence of an unresolved application result are
    // independent. In particular, arithmetic and built-in functions can infer a
    // concrete result from just one operand. A slot reads its producing scope.
    internal bool HasUnresolvedResult(SqlExpression expression)
    {
        if (!_functions.Catalog.HasPolymorphicResults) { return false; }
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (IsBoundValue(expression))
        {
            if (_projectionSources is not null && _projectionSources.TryGetValue(expression, out var output))
            { return output.HasUnresolvedResult; }
            if (_typing?.SlotScope is { } source) { return source.HasUnresolvedResult(expression); }
        }
        switch (expression)
        {
            case SqlColumnReferenceExpression column:
                return ColumnMetadata(column).HasUnresolvedResult;
            case SqlSubqueryExpression or SqlQuantifiedComparisonExpression or SqlInExpression { Subquery: not null }:
                if (_subquerySlots is not null && _subquerySlots.TryGetValue(expression, out var slot) && slot.HasUnresolvedResult)
                { return true; }
                break;
            case SqlWindowExpression window:
                if (HasUnresolvedResult(window.Function)) { return true; }
                break;
            case SqlFunctionCallExpression call when !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName)
                && !SqlStandardLibrary.IsGrouping(call.FunctionName) && !SqlSequenceExecution.IsFunction(call.FunctionName)
                && TypeCall(call) is { Function: not null } typed:
                if (typed.HasUnresolvedResult) { return true; }
                if (call.Filter is null && call.OrderBy.Count == 0) { return false; }
                break;
            case SqlLiteralExpression or SqlParameterExpression:
                return false;
        }
        foreach (var child in SqlPlanner.Children(expression))
        {
            if (HasUnresolvedResult(child)) { return true; }
        }
        return false;
    }

    private void ValidateAlternativeSource(SqlExpression expression, DatabaseType type, bool jsonPosition, SqlExpressionEvaluator callScope)
    {
        // Unsupported CLR parameters have no SQL type. Follow their transparent
        // wrappers without changing the treatment of ordinary NULL values.
        if (type != DatabaseType.Null) { return; }
        RuntimeHelpers.EnsureSufficientExecutionStack();
        while (expression is SqlCollateExpression collate) { expression = collate.Operand; }
        if (expression is SqlUnaryExpression { Operator: SqlUnaryOperator.Plus or SqlUnaryOperator.Negate } unary)
        {
            callScope.ValidateAlternativeSource(unary.Operand, type, jsonPosition, callScope);
            return;
        }
        if (expression is SqlWindowExpression window)
        {
            callScope.ValidateAlternativeSource(window.Function, type, jsonPosition, callScope);
            return;
        }
        if (expression is SqlFunctionCallExpression nullIf && nullIf.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase)
            && nullIf.Arguments.Count > 0)
        {
            callScope.ValidateAlternativeSource(nullIf.Arguments[0], type, jsonPosition, callScope);
            return;
        }
        if (expression is SqlParameterExpression parameter && TryGetParameterValue(parameter, out var value)
            && value is not null && ValueTypeOf(value) == DatabaseType.Null)
        {
            if (jsonPosition) { throw SqlJsonAccess.Signature(expression.Location); }
            throw UnresolvedAlternative(expression);
        }
        if (!jsonPosition && expression is SqlFunctionCallExpression function
            && !SqlStandardLibrary.IsEvaluatorForm(function.FunctionName)
            && callScope.TypeCall(function).Function is { ReturnType.IsPseudo: true } resolved)
        {
            // Built-ins with unknown results pass through their ANYELEMENT value;
            // native MIN/MAX additionally retain their unknown result-slot exemption.
            for (int index = 0; index < resolved.ParameterTypes.Length; index++)
            {
                if (resolved.ParameterTypes[index] == SqlType.AnyElement)
                { callScope.ValidateAlternativeSource(function.Arguments[index], type, jsonPosition, callScope); }
            }
        }
    }

    private static SqlPlanningException UnresolvedAlternative(SqlExpression expression)
        => new("CS02080", ErrorMessages.AlternativeTypeUnresolved, expression.Location);

    private static DatabaseType ScalarNumericAlternative(DatabaseType first, DatabaseType next)
    {
        if (first == DatabaseType.Float64 || next == DatabaseType.Float64) { return DatabaseType.Float64; }
        if (first == DatabaseType.Float32 || next == DatabaseType.Float32) { return DatabaseType.Float32; }
        if (first == DatabaseType.Decimal || next == DatabaseType.Decimal) { return DatabaseType.Decimal; }
        if (first == DatabaseType.Int64 || next == DatabaseType.Int64) { return DatabaseType.Int64; }
        if (first == DatabaseType.Int32 || next == DatabaseType.Int32) { return DatabaseType.Int32; }
        return first == DatabaseType.Int16 || next == DatabaseType.Int16 ? DatabaseType.Int16 : DatabaseType.Int8;
    }

    private SqlBoundExpression BindAlternativeOperand(SqlExpression expression, out SqlCollationCandidate collation, bool statisticsInput, Dictionary<SqlExpression, DatabaseType> types, bool jsonPosition = false)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (_valueOrdinals is not null && _valueOrdinals.ContainsKey(expression))
        { return Bind(expression, out collation, statisticsInput: statisticsInput); }
        switch (expression)
        {
            case SqlCaseExpression conditional: return BindCase(conditional, out collation, false, statisticsInput, types, jsonPosition);
            case SqlFunctionCallExpression call when SqlStandardLibrary.IsCommonTypeForm(call.FunctionName)
                || call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase):
                return BindCall(call, out collation, false, statisticsInput, types, jsonPosition);
            case SqlCollateExpression collate:
                var operand = BindAlternativeOperand(collate.Operand, out var candidate, statisticsInput, types, jsonPosition);
                collation = CollationOf(collate, [candidate]);
                return operand;
        }
        if (TrySignedIntegerLiteral(expression, out int index)) { collation = default; return new SqlBoundConstant(index); }
        if (expression is SqlLiteralExpression { LiteralType: SqlLiteralType.Integer } integer
            && int.TryParse(integer.Value, NumberStyles.None, CultureInfo.InvariantCulture, out index))
        { collation = default; return new SqlBoundConstant(index); }
        if (expression is SqlUnaryExpression { Operator: SqlUnaryOperator.Plus,
            Operand: SqlLiteralExpression { LiteralType: SqlLiteralType.Integer } positive }
            && int.TryParse(positive.Value, NumberStyles.None, CultureInfo.InvariantCulture, out index))
        { collation = default; return new SqlBoundConstant(index); }
        if (expression is SqlUnaryExpression { Operator: SqlUnaryOperator.Plus or SqlUnaryOperator.Negate,
            Operand: SqlLiteralExpression { LiteralType: SqlLiteralType.Integer or SqlLiteralType.Float } })
        {
            var bound = Bind(expression, out collation, statisticsInput: statisticsInput);
            return bound is SqlBoundConstant ? new SqlBoundConstant(Evaluate(bound, [])) : bound;
        }
        return Bind(expression, out collation, statisticsInput: statisticsInput);
    }

    // The general evaluator widens unary minus to BIGINT. PostgreSQL folds a signed
    // integer literal first, including selectors and CASE/COALESCE alternatives.
    internal static bool TrySignedIntegerLiteral(SqlExpression expression, out int index)
    {
        index = 0;
        return expression is SqlUnaryExpression { Operator: SqlUnaryOperator.Negate,
            Operand: SqlLiteralExpression { LiteralType: SqlLiteralType.Integer } literal }
            && int.TryParse("-" + literal.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out index);
    }

    private SqlBoundExpression CoerceAlternative(SqlExpression syntax, SqlBoundExpression operand, DatabaseType type,
        Dictionary<SqlExpression, DatabaseType> types, bool jsonPosition = false, DatabaseTypeInfo? element = null)
    {
        var source = AlternativeResultType(syntax, alternative: true, types, jsonPosition: jsonPosition);
        while (syntax is SqlCollateExpression collate) { syntax = collate.Operand; }
        if (source == DatabaseType.Null && type == DatabaseType.Boolean && TryBooleanLiteral(syntax, out bool flag))
        { return new SqlBoundConstant(flag); }
        if (operand is SqlBoundConstant { Value: null }) { return operand; }
        if (source == type && !SqlFunctionResolver.IsNumeric(type) &&
            (element is null || ElementOf(syntax)?.Type == element.Type)) { return operand; }
        var target = SqlType.ForStorage(element is null ? new DatabaseTypeInfo(type) : ArrayType(element));
        // Declared alternatives use built-in implicit conversions only. Unknown
        // literals additionally use the built-in input conversion for their target.
        var conversions = SqlStandardCasts.AlternativeCasts(element?.Type ?? type,
            source == DatabaseType.Null && syntax is SqlLiteralExpression { LiteralType: SqlLiteralType.String });
        var cast = new SqlBoundCast(operand, target.Name, target, conversions,
            _functions.Database, _defaultCollation, syntax.Location, source);
        // Unknown literal input conversion belongs to analysis, including skipped branches.
        if (operand is not SqlBoundConstant) { return cast; }
        if (operand is SqlBoundConstant { FoldedFrom: not null }) { return FoldCast(cast); }
        try
        {
            var value = Evaluate(cast, []);
            return operand is SqlBoundParameterConstant ? new SqlBoundParameterConstant(value) : new SqlBoundConstant(value);
        }
        catch (SqlEvaluationException failure) when (syntax is SqlLiteralExpression { LiteralType: SqlLiteralType.String }
            && failure.Diagnostics[0].Code == SqlEvaluationException.CannotCastCode && type == DatabaseType.Boolean)
        {
            throw SqlEvaluationException.CastValueFailed(failure.Message, new FormatException(failure.Message, failure)).At(syntax.Location);
        }
    }
}
