using System;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>SQL conversions and comparisons retain the named type until result delivery.</summary>
internal static class SqlEnumOperations
{
    internal static int Compare(SqlEnumValue left, SqlEnumValue right)
    {
        if (!string.Equals(left.TypeName, right.TypeName, StringComparison.OrdinalIgnoreCase))
        {
            throw Mismatch();
        }
        return left.Label.Key.Span.SequenceCompareTo(right.Label.Key.Span);
    }

    internal static SqlEnumValue Convert(this SqlEnumDefinition type, object value)
    {
        if (value is SqlEnumValue item && type.Name.Equals(item.TypeName, StringComparison.OrdinalIgnoreCase))
        {
            return type.Read(item.Label.Id);
        }
        if (value is not string text) { throw Mismatch(); }
        return type.Find(text) ?? throw SqlEvaluationException.InvalidEnumLabel(type.Name, text);
    }

    internal static SqlExecutionException UnexpectedResult(string expression, SqlEnumValue label, SqlType expected)
        => new(SqlExecutionException.DatatypeMismatchCode, string.Format(System.Globalization.CultureInfo.CurrentCulture,
            ErrorMessages.UnexpectedEnumResult, expression, label.TypeName, expected.Name));

    internal static SqlPlanningException Mismatch()
        => new(SqlExecutionException.DatatypeMismatchCode, ErrorMessages.EnumMismatch);
}
