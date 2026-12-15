using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    // The SQL descriptor is text at the public boundary. Resolve the named
    // identity here, while expressions still distinguish unknowns from TEXT.
    internal SqlEnumDefinition? EnumType(SqlExpression expression)
        => EnumByName(OutputDomainName(expression));

    // TEXT and an enum share a storage descriptor. Only the consumer knows
    // whether to keep the ordered value or request the label. Convert the
    // complete expression here, after resolving alternatives and overloads.
    internal SqlBoundExpression BindTextArgument(SqlExpression syntax, SqlBoundExpression value)
    {
        if (!_functions.Types.HasEnums || EnumType(syntax) is null) { return value; }
        if (value is SqlBoundConstant { Value: SqlEnumValue label })
        {
            string text = SqlCastText.Format(label);
            return value is SqlBoundParameterConstant ? new SqlBoundParameterConstant(text) : new SqlBoundConstant(text);
        }
        return new SqlBoundCast(value, "TEXT", SqlType.Text, ResolveExpressionCasts(syntax, null, SqlType.Text, syntax.Location),
            _functions.Database, _defaultCollation, syntax.Location, DatabaseType.String);
    }

    internal SqlEnumDefinition? EnumByName(string? name)
        => name is not null && _functions.Types.TryGetDomain(name, out var type) ? type.Enum : null;

    // Visit each branch only once. Looking first for an enum and then again
    // for an ordinary domain doubles the work at every nested alternative.
    private string? MergeAlternativeDomain(string? current, SqlExpression next)
    {
        if (current is null && !_functions.Types.HasEnums) { return null; }
        if (EnumByName(current) is { } known) { return known.Name; }
        string? name = OutputDomainName(next);
        return string.Equals(current, name, StringComparison.OrdinalIgnoreCase) ? current : EnumByName(name)?.Name;
    }

    private static bool IsExtremum(SqlFunctionCallExpression call)
        => call.Arguments.Count > 0 && (call.FunctionName.Equals("MIN", StringComparison.OrdinalIgnoreCase) ||
            call.FunctionName.Equals("MAX", StringComparison.OrdinalIgnoreCase));

    // Only the non-column group gets a common operand. If its types are
    // incompatible PostgreSQL falls back to individual equality operators.
    // An unknown on the left can resolve differently for each equality.
    private bool TryBindEnumGroup(SqlExpression input, IReadOnlyList<SqlExpression> values,
        bool[] referencesColumn, SqlBoundExpression[] candidates, ref SqlBoundExpression commonOperand)
    {
        var target = EnumType(input);
        bool otherType = false;
        for (int i = 0; i < values.Count; i++)
        {
            if (referencesColumn[i]) { continue; }
            if (EnumType(values[i]) is { } type)
            {
                if (target is not null && target != type) { return false; }
                target = type;
            }
            else if (InComparisonType(values[i]) != DatabaseType.Null) { otherType = true; }
        }
        if (target is null) { return true; }
        if (otherType) { return false; }
        commonOperand = BindEnum(input, commonOperand, target);
        for (int i = 0; i < values.Count; i++)
        {
            if (!referencesColumn[i]) { candidates[i] = BindEnum(values[i], candidates[i], target); }
        }
        return true;
    }

    internal SqlBoundExpression BindEnum(SqlExpression syntax, SqlBoundExpression bound, SqlEnumDefinition target)
    {
        while (syntax is SqlCollateExpression collate) { syntax = collate.Operand; }
        if (syntax is SqlLiteralExpression { LiteralType: SqlLiteralType.Null }) { return bound; }
        if (syntax is SqlLiteralExpression { LiteralType: SqlLiteralType.String } literal)
        {
            return new SqlBoundConstant(target.Convert(literal.Value));
        }
        if (syntax is SqlParameterExpression && bound is SqlBoundParameterConstant { Value: SqlEnumValue or null })
        {
            return bound;
        }
        if (syntax is SqlParameterExpression && bound is SqlBoundParameter parameter)
        {
            // The cache must rebind the current text, including when a later
            // execution uses a label absent from the original declaration.
            return new SqlBoundParameterConstant(parameter.Value is null ? null : target.Convert(parameter.Value));
        }
        if (EnumType(syntax) != target) { throw SqlEnumOperations.Mismatch().At(syntax.Location); }
        return bound;
    }
}
