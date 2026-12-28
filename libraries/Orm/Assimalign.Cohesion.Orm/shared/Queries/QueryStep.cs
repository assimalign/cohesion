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

    internal sealed record Skip(Expression Count) : QueryStep;

    internal sealed record Take(Expression Count) : QueryStep;

    internal sealed record Select(LambdaExpression Selector) : QueryStep;

    /// <summary>
    /// Returns the number of results instead of them. It comes last.
    /// </summary>
    internal sealed record CountResults : QueryStep;

    /// <summary>
    /// Loads a relationship.
    /// </summary>
    /// <param name="Path">The relationships that lead from the entity of the query to the related one.</param>
    /// <param name="Filter">The calls on the list with the related entities.</param>
    internal sealed record Include(EntityLink[] Path, IReadOnlyList<QueryStep> Filter) : QueryStep;
}
