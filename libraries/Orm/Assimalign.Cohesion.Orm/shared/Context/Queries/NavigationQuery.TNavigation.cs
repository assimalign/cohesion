using System;
using System.Collections.Generic;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Collects the calls on a query whose last one includes a relationship.
/// </summary>
/// <typeparam name="T">The entity class of the query.</typeparam>
/// <typeparam name="TNavigation">The class of the related entities.</typeparam>
internal sealed class NavigationQuery<T, TNavigation> : NavigationQuery<T>, IOrmNavigationQuery<T, TNavigation>
{
    public NavigationQuery(UnitOfWork work, EntityMap map, IReadOnlyList<QueryStep> steps)
        : base(work, map, steps)
    {
    }

    private EntityLink[] Path => ((QueryStep.Include)Steps[^1]).Path;

    public IOrmNavigationQuery<T, TNested> ThenInclude<TNested>(Expression<Func<TNavigation, TNested?>> navigation)
        where TNested : class, IOrmEntity<TNested>
        => AddInclude<TNested>(Path, navigation);

    public IOrmNavigationQuery<T, TNested> ThenInclude<TNested>(Expression<Func<TNavigation, IEnumerable<TNested>?>> navigation)
        where TNested : class, IOrmEntity<TNested>
        => AddInclude<TNested>(Path, navigation);
}
