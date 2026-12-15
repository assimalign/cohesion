using System;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Compares a scalar against the elements of an array with ANY, SOME or ALL.</summary>
public sealed class SqlQuantifiedArrayComparisonExpression : SqlExpression
{
    internal SqlQuantifiedArrayComparisonExpression(SqlExpression operand, SqlBinaryOperator comparison,
        SqlComparisonQuantifier quantifier, SqlExpression array, Location location) : base(location)
    {
        Operand = operand;
        Operator = comparison;
        Quantifier = quantifier;
        Array = array;
        Depth = 1 + Math.Max(operand.Depth, array.Depth);
    }

    /// <summary>Gets the scalar left operand.</summary>
    public SqlExpression Operand { get; }

    /// <summary>Gets the comparison operator.</summary>
    public SqlBinaryOperator Operator { get; }

    /// <summary>Gets the written quantifier.</summary>
    public SqlComparisonQuantifier Quantifier { get; }

    /// <summary>Gets the array supplying the comparison candidates.</summary>
    public SqlExpression Array { get; }
}
