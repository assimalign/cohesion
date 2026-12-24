using System.Collections.Generic;
using System.Linq.Expressions;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Is one call on a query.
/// </summary>
internal abstract record SqlQueryStep
{
    internal sealed record Find(EntityKey Key) : SqlQueryStep;

    internal sealed record Where(LambdaExpression Predicate) : SqlQueryStep;

    internal sealed record OrderBy(LambdaExpression Key, bool IsDescending, bool IsFirst) : SqlQueryStep;

    internal sealed record Skip(int Count) : SqlQueryStep;

    internal sealed record Take(int Count) : SqlQueryStep;

    internal sealed record Select(LambdaExpression Selector) : SqlQueryStep;

    internal sealed record Include(SqlLink Link, IReadOnlyList<SqlQueryStep> Steps) : SqlQueryStep;
}
