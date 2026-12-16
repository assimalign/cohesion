using System;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Accesses an element or an inclusive slice of a one-dimensional array.</summary>
public sealed class SqlArraySubscriptExpression : SqlExpression
{
    internal SqlArraySubscriptExpression(SqlExpression operand, SqlExpression? lowerBound,
        SqlExpression? upperBound, bool isSlice, Location location) : base(location)
    {
        Operand = operand;
        LowerBound = lowerBound;
        UpperBound = upperBound;
        IsSlice = isSlice;
        Depth = 1 + Math.Max(operand.Depth, Math.Max(lowerBound?.Depth ?? 0, upperBound?.Depth ?? 0));
    }

    /// <summary>Gets the array expression.</summary>
    public SqlExpression Operand { get; }

    /// <summary>Gets the first index of a slice, or null when omitted.</summary>
    public SqlExpression? LowerBound { get; }

    /// <summary>Gets the element index or the inclusive upper bound of a slice, if supplied.</summary>
    public SqlExpression? UpperBound { get; }

    /// <summary>Gets whether the brackets select a slice.</summary>
    public bool IsSlice { get; }
}
