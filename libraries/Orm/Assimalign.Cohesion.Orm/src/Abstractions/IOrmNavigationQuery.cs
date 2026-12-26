using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes a database query for entities, which can load their relationships in the same request.
/// </summary>
/// <typeparam name="T">The entity class.</typeparam>
/// <remarks>
/// <para>
/// <see cref="IOrmQuery{T}.Select{TResult}"/> ends this query, because its results no longer have to be entities. Every
/// other composition method returns a query that can include more relationships.
/// </para>
/// <para>
/// A relationship is loaded once, however often a query names it. To load two relationships below the same one, start
/// again from the entity:
/// <c>Include(o => o.Lines).ThenInclude(l => l.Product).Include(o => o.Lines).ThenInclude(l => l.Discount)</c>.
/// </para>
/// </remarks>
public interface IOrmNavigationQuery<T> : IOrmQuery<T>
{
    /// <summary>
    /// Loads one related entity in the same request.
    /// </summary>
    /// <typeparam name="TNavigation">The class of the related entity.</typeparam>
    /// <param name="navigation">
    /// The property to load. A path through several properties, such as <c>o => o.Customer!.Referrer</c>, loads each of them.
    /// </param>
    /// <returns>A new query that includes the relationship, and that can go on with the related entity.</returns>
    /// <exception cref="ArgumentException"><paramref name="navigation"/> does not name a relationship of the entity.</exception>
    IOrmNavigationQuery<T, TNavigation> Include<TNavigation>(Expression<Func<T, TNavigation?>> navigation)
        where TNavigation : class, IOrmEntity<TNavigation>;

    /// <summary>
    /// Loads a list of related entities in the same request.
    /// </summary>
    /// <typeparam name="TNavigation">The class of the related entities.</typeparam>
    /// <param name="navigation">
    /// The property to load, and what to load of it for each entity, such as
    /// <c>c => c.Orders!.Where(o => o.Total > 10).OrderByDescending(o => o.Id).Take(5)</c>. The calls can be <c>Where</c>,
    /// <c>OrderBy</c>, <c>OrderByDescending</c>, <c>ThenBy</c>, <c>ThenByDescending</c>, <c>Skip</c> and <c>Take</c>.
    /// </param>
    /// <returns>A new query that includes the relationship, and that can go on with the related entities.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="navigation"/> does not name a relationship of the entity, calls anything else on it, or uses the
    /// entity itself in a condition or an order. Or another <c>Include</c> of the query already filters, orders or limits
    /// the list.
    /// </exception>
    IOrmNavigationQuery<T, TNavigation> Include<TNavigation>(Expression<Func<T, IEnumerable<TNavigation>?>> navigation)
        where TNavigation : class, IOrmEntity<TNavigation>;

    /// <summary>
    /// Filters the results by a condition.
    /// </summary>
    /// <param name="predicate">The condition each result must satisfy.</param>
    /// <returns>A new query with the filter.</returns>
    new IOrmNavigationQuery<T> Where(Expression<Func<T, bool>> predicate);

    /// <summary>
    /// Sorts the results in ascending order.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort key.</typeparam>
    /// <param name="key">The expression that supplies the sort key.</param>
    /// <returns>A new query with this ordering.</returns>
    new IOrmNavigationQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> key);

    /// <summary>
    /// Sorts the results in descending order.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort key.</typeparam>
    /// <param name="key">The expression that supplies the sort key.</param>
    /// <returns>A new query with this ordering.</returns>
    new IOrmNavigationQuery<T> OrderByDescending<TKey>(Expression<Func<T, TKey>> key);

    /// <summary>
    /// Sorts results that tie under the preceding ordering in ascending order.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort key.</typeparam>
    /// <param name="key">The expression that supplies the sort key.</param>
    /// <returns>A new query with this ordering.</returns>
    /// <exception cref="InvalidOperationException">No ordering precedes this method.</exception>
    new IOrmNavigationQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> key);

    /// <summary>
    /// Sorts results that tie under the preceding ordering in descending order.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort key.</typeparam>
    /// <param name="key">The expression that supplies the sort key.</param>
    /// <returns>A new query with this ordering.</returns>
    /// <exception cref="InvalidOperationException">No ordering precedes this method.</exception>
    new IOrmNavigationQuery<T> ThenByDescending<TKey>(Expression<Func<T, TKey>> key);

    /// <summary>
    /// Skips the specified number of results from the start of the sequence.
    /// </summary>
    /// <param name="count">The number of results to skip.</param>
    /// <returns>A new query that skips these results.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    new IOrmNavigationQuery<T> Skip(int count);

    /// <summary>
    /// Takes up to the specified number of results from the start of the sequence.
    /// </summary>
    /// <param name="count">The number of results to take.</param>
    /// <returns>A new query with this limit applied.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    new IOrmNavigationQuery<T> Take(int count);
}
