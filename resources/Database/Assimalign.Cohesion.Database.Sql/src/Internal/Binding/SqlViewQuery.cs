using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlViewQuery
{
    // Definition binding uses the rendered query so edits can be applied to the
    // stored text. SameQuery has verified that both trees have the same nodes.
    // Walk them together only on error to locate the user's second operand.
    internal static SqlPlanningException LocateMismatch(SqlPlanningException failure, SqlQueryBodyExpression rendered,
        SqlQueryBodyExpression original)
    {
        var diagnostic = failure.Diagnostics[0];
        using var authored = Nodes(original).GetEnumerator();
        foreach (var node in Nodes(rendered))
        {
            if (!authored.MoveNext()) { break; }
            var span = SqlCollationCandidate.OperandLocation(node);
            if (span is not null && span.Start == diagnostic.Start && span.End == diagnostic.End)
            {
                return new SqlPlanningException(diagnostic.Code!, failure.Message,
                    SqlCollationCandidate.OperandLocation(authored.Current), failure);
            }
        }
        return failure;
    }

    internal static IEnumerable<SqlExpression> Nodes(SqlQueryBodyExpression query)
        => SqlPersistedExpressionWalk.Nodes(query);

    internal static IEnumerable<SqlExpression> Nodes(SqlExpression expression, bool queries = true)
        => SqlPersistedExpressionWalk.Nodes(expression, queries);

    internal static IEnumerable<SqlRelationReference> Relations(IReadOnlyList<SqlFromItem> sources)
        => SqlPersistedExpressionWalk.Relations(sources);

    internal static IEnumerable<SqlExpression> Expressions(SqlQueryBodyExpression query)
        => SqlPersistedExpressionWalk.Expressions(query);
}
