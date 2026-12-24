using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlViewQuery
{
    internal static IEnumerable<SqlExpression> Nodes(SqlQueryBodyExpression query)
        => SqlPersistedExpressionWalk.Nodes(query);

    internal static IEnumerable<SqlExpression> Nodes(SqlExpression expression, bool queries = true)
        => SqlPersistedExpressionWalk.Nodes(expression, queries);

    internal static IEnumerable<SqlRelationReference> Relations(IReadOnlyList<SqlFromItem> sources)
        => SqlPersistedExpressionWalk.Relations(sources);

    internal static IEnumerable<SqlExpression> Expressions(SqlQueryBodyExpression query)
        => SqlPersistedExpressionWalk.Expressions(query);
}
