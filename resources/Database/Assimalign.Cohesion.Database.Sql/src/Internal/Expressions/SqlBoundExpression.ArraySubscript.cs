using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed class SqlBoundArraySubscript : SqlBoundExpression
{
    internal SqlBoundArraySubscript(SqlBoundExpression operand, SqlBoundExpression? lowerBound,
        SqlBoundExpression? upperBound, bool isSlice, Location? location) : base(SqlBoundExpressionKind.ArraySubscript)
    {
        Operand = operand;
        LowerBound = lowerBound;
        UpperBound = upperBound;
        IsSlice = isSlice;
        Location = location;
    }

    internal SqlBoundExpression Operand { get; }
    internal SqlBoundExpression? LowerBound { get; }
    internal SqlBoundExpression? UpperBound { get; }
    internal bool IsSlice { get; }
    internal Location? Location { get; }
}
