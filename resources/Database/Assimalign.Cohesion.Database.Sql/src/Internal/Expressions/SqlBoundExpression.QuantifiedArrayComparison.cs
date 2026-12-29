using System.Threading;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed class SqlBoundQuantifiedArrayComparison : SqlBoundExpression
{
    internal SqlBoundQuantifiedArrayComparison(SqlBoundExpression operand, SqlBoundExpression array, SqlBinaryOperator op,
        SqlComparisonQuantifier quantifier, SqlBoundCollation collation, Location? location)
        : base(SqlBoundExpressionKind.QuantifiedArrayComparison)
    {
        Operand = operand;
        Array = array;
        Operator = op;
        Quantifier = quantifier;
        Collation = collation;
        Location = location;
    }

    internal SqlBoundExpression Operand { get; }
    internal SqlBoundExpression Array { get; }
    internal SqlBinaryOperator Operator { get; }
    internal SqlComparisonQuantifier Quantifier { get; }
    internal SqlBoundCollation Collation { get; }
    internal Location? Location { get; }

    private object? _lookup;

    internal SqlMembershipSet? Lookup(SqlArray array, bool all, bool approximate, CancellationToken token)
        => array.Values.Length <= SqlMembershipSet.LinearLimit || Array is not (SqlBoundConstant or SqlBoundParameter)
            ? null : SqlMembershipSet.Fixed(ref _lookup, array.Values, Collation, Operator, all, approximate, token);
}
