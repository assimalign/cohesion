using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A bound row count, initialized once for each execution of a relation.</summary>
internal sealed record SqlRowCount(SqlBoundExpression? Expression, string Clause, Location? Location, long Count = long.MaxValue)
{
    /// <summary>
    /// The limit of a query that EXISTS runs: its first row decides, so nothing after it is read.
    /// </summary>
    internal static readonly SqlRowCount FirstRow = new(null, "LIMIT", null, 1);

    // While the expression is bound, Count is the upper bound supplied by a consumer.
    // The operand must still evaluate and validate its own LIMIT exactly once.
    internal long? KnownCount => Expression switch
    {
        null => Count,
        SqlBoundConstant constant => NonNegative(constant.Value),
        SqlBoundParameter parameter => NonNegative(parameter.Value),
        _ => null,
    };

    private long? NonNegative(object? value) => value switch
    {
        sbyte n when n >= 0 => Math.Min(Count, n),
        short n when n >= 0 => Math.Min(Count, n),
        int n when n >= 0 => Math.Min(Count, n),
        long n when n >= 0 => Math.Min(Count, n),
        _ => null,
    };

    internal SqlRowCount Initialize(SqlExpressionEvaluator evaluator)
    {
        if (Expression is null) { return this; }
        return this with { Expression = null, Count = Validate(evaluator.Evaluate(Expression, [])) };
    }

    internal long Validate(object? value) => NonNegative(value) ??
        throw new SqlPlanningException("CS02018", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.CountNonNegative, Clause), Location);

    public override string ToString() => Expression is null ? Count.ToString(CultureInfo.InvariantCulture)
        : Expression is SqlBoundConstant constant ? Convert.ToString(constant.Value, CultureInfo.InvariantCulture) ?? "NULL" : "expression";
}
