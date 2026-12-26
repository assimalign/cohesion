using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes a database query that has just included a relationship, and that can go on with the related entities.
/// </summary>
/// <typeparam name="T">The entity class of the query. It stays the type of each result.</typeparam>
/// <typeparam name="TNavigation">The class of the related entities.</typeparam>
public interface IOrmNavigationQuery<T, TNavigation> : IOrmNavigationQuery<T>
{
    /// <summary>
    /// Loads one entity that is related to those of the last <c>Include</c> or <c>ThenInclude</c>.
    /// </summary>
    /// <typeparam name="TNested">The class of the entity to load.</typeparam>
    /// <param name="navigation">The property to load, or a path through several properties that loads each of them.</param>
    /// <returns>A new query that includes the relationship too, and that can go on with the loaded entity.</returns>
    /// <exception cref="ArgumentException"><paramref name="navigation"/> does not name a relationship of the related entity.</exception>
    IOrmNavigationQuery<T, TNested> ThenInclude<TNested>(Expression<Func<TNavigation, TNested?>> navigation)
        where TNested : class, IOrmEntity<TNested>;

    /// <summary>
    /// Loads a list of entities that are related to those of the last <c>Include</c> or <c>ThenInclude</c>.
    /// </summary>
    /// <typeparam name="TNested">The class of the entities to load.</typeparam>
    /// <param name="navigation">
    /// The property to load, and what to load of it for each related entity, with the calls that
    /// <see cref="IOrmNavigationQuery{T}.Include{TNavigation}(Expression{Func{T, IEnumerable{TNavigation}}})"/> allows.
    /// </param>
    /// <returns>A new query that includes the relationship too, and that can go on with the loaded entities.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="navigation"/> does not name a relationship of the related entity, calls anything else on it, or uses
    /// the related entity itself in a condition or an order. Or the query already filters, orders or limits this list.
    /// </exception>
    IOrmNavigationQuery<T, TNested> ThenInclude<TNested>(Expression<Func<TNavigation, IEnumerable<TNested>?>> navigation)
        where TNested : class, IOrmEntity<TNested>;
}
