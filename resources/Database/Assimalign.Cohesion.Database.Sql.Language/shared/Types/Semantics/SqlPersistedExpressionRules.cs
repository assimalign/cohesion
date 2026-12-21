using System;

// Deviates from the repo RootNamespace rule per shared-source design: these rules keep their
// owning SQL language namespace when compiled into other assemblies.
namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

internal static class SqlPersistedExpressionRules
{
    internal static bool IsDefaultLiteral(SqlExpression expression)
        => LiteralOperand(expression) is not null;

    // The only operator allowed on a literal DEFAULT is one numeric minus.
    internal static SqlLiteralExpression? LiteralOperand(SqlExpression expression)
        => expression switch
        {
            SqlLiteralExpression literal => literal,
            SqlUnaryExpression
            {
                Operator: SqlUnaryOperator.Negate,
                Operand: SqlLiteralExpression { LiteralType: SqlLiteralType.Integer or SqlLiteralType.Float } number
            } => number,
            _ => null,
        };

    internal static bool IsSequenceFunction(string name)
        => name.ToUpperInvariant() is "NEXTVAL" or "CURRVAL" or "SETVAL" or "LASTVAL";

    internal static bool IsSequenceReference(SqlExpression node)
        => node is SqlCastExpression cast && cast.TargetType.Equals("REGCLASS", StringComparison.OrdinalIgnoreCase) ||
            node is SqlNextValueExpression || node is SqlFunctionCallExpression call && IsSequenceFunction(call.FunctionName);
}
