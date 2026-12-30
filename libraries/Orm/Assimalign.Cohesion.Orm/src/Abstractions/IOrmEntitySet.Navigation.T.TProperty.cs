using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Represents an entity set that has just included a relationship, and that can go on with the related entities.
/// </summary>
/// <typeparam name="T">The entity class of the set. It stays the type of each result.</typeparam>
/// <typeparam name="TProperty">The class of the related entities.</typeparam>
/// <remarks>
/// It is still a set. <see cref="IOrmEntitySet{T}.FindAsync"/> looks only among the results of the query and loads the
/// included relationships too. The other methods work as on the set itself.
/// </remarks>
public interface IOrmNavigationEntitySet<T, TProperty> : IOrmNavigationEntitySet<T>
    where T : class, IOrmEntity<T>
    where TProperty : class, IOrmEntity<TProperty>
{
    /// <summary>
    /// Loads one entity that is related to those of the last <c>Include</c> or <c>ThenInclude</c>.
    /// </summary>
    /// <typeparam name="TNested">The class of the entity to load.</typeparam>
    /// <param name="navigation">The property to load, or a path through several properties that loads each of them.</param>
    /// <returns>A set that loads the relationship too, and that can go on with the loaded entity.</returns>
    /// <exception cref="ArgumentException"><paramref name="navigation"/> does not name a relationship of the related entity.</exception>
    IOrmNavigationEntitySet<T, TNested> ThenInclude<TNested>(
        Expression<Func<TProperty, TNested?>> navigation)
        where TNested : class, IOrmEntity<TNested>;

    /// <summary>
    /// Loads a list of entities that are related to those of the last <c>Include</c> or <c>ThenInclude</c>.
    /// </summary>
    /// <typeparam name="TNested">The class of the entities to load.</typeparam>
    /// <param name="navigation">
    /// The property to load, and what to load of it for each related entity, with the calls that
    /// <see cref="IOrmNavigationEntitySet{T}.Include{TProperty}(Expression{Func{T, IEnumerable{TProperty}}})"/> allows.
    /// </param>
    /// <returns>A set that loads the relationship too, and that can go on with the loaded entities.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="navigation"/> does not name a relationship of the related entity, calls anything else on it, or uses
    /// the related entity itself in a condition or an order. Or the set already filters, orders or limits this list.
    /// </exception>
    IOrmNavigationEntitySet<T, TNested> ThenInclude<TNested>(
        Expression<Func<TProperty, IEnumerable<TNested>?>> navigation)
        where TNested : class, IOrmEntity<TNested>;
}
