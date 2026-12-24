using System.Collections.Generic;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Is one call on a query.
/// </summary>
internal abstract record QueryStep
{
    internal sealed record Find(EntityKey Key) : QueryStep;

    internal sealed record Where(LambdaExpression Predicate) : QueryStep;

    internal sealed record OrderBy(LambdaExpression Key, bool IsDescending, bool IsFirst) : QueryStep;

    internal sealed record Skip(int Count) : QueryStep;

    internal sealed record Take(int Count) : QueryStep;

    internal sealed record Select(LambdaExpression Selector) : QueryStep;

    internal sealed record Include(EntityLink Link, IReadOnlyList<QueryStep> Steps) : QueryStep;
}
