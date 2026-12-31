using System;
using System.Collections.Generic;
using System.Linq.Expressions;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Is a query whose last call included a relationship.
/// </summary>
/// <typeparam name="T">The entity class of the set.</typeparam>
/// <typeparam name="TProperty">The class of the related entities.</typeparam>
internal sealed class EntitySet<T, TProperty> : EntitySet<T>, IOrmNavigationEntitySet<T, TProperty>
    where T : class, IOrmEntity<T>
    where TProperty : class, IOrmEntity<TProperty>
{
    private readonly EntityLink[] _path;

    public EntitySet(EntityQueryProvider queries, IncludeExpression expression)
        : base(queries, expression)
    {
        _path = expression.Step.Path;
    }

    public IOrmNavigationEntitySet<T, TNested> ThenInclude<TNested>(Expression<Func<TProperty, TNested?>> navigation)
        where TNested : class, IOrmEntity<TNested>
        => AddInclude<TNested>(_path, navigation);

    public IOrmNavigationEntitySet<T, TNested> ThenInclude<TNested>(Expression<Func<TProperty, IEnumerable<TNested>?>> navigation)
        where TNested : class, IOrmEntity<TNested>
        => AddInclude<TNested>(_path, navigation);
}
