using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Represents an entity set that can load relationships in the same request. Only a database that can follow a
/// relationship in a query provides such a set.
/// </summary>
/// <typeparam name="T">The entity class.</typeparam>
/// <remarks>
/// <para>
/// A call of LINQ, such as <c>Where</c>, returns an <see cref="IQueryable{T}"/>. The extension method <c>Include</c> goes on
/// from there: <c>Users.Where(u => u.Name == name).Include(u => u.Profile)</c>. The place of an <c>Include</c> does not
/// change the results.
/// </para>
/// <para>
/// A relationship is loaded once, however often a query names it. To load two relationships below the same one, start
/// again from the entity:
/// <c>Include(o => o.Lines).ThenInclude(l => l.Product).Include(o => o.Lines).ThenInclude(l => l.Discount)</c>.
/// </para>
/// </remarks>
public interface IOrmNavigationEntitySet<T> : IOrmQueryableEntitySet<T> where T : class, IOrmEntity<T>
{
    /// <summary>
    /// Loads one related entity in the same request.
    /// </summary>
    /// <typeparam name="TProperty">The class of the related entity.</typeparam>
    /// <param name="navigation">
    /// The property to load. A path through several properties, such as <c>o => o.Customer!.Referrer</c>, loads each of them.
    /// </param>
    /// <returns>A set that loads the relationship, and that can go on with the related entity.</returns>
    /// <exception cref="ArgumentException"><paramref name="navigation"/> does not name a relationship of the entity.</exception>
    IOrmNavigationEntitySet<T, TProperty> Include<TProperty>(
        Expression<Func<T, TProperty?>> navigation)
        where TProperty : class, IOrmEntity<TProperty>;

    /// <summary>
    /// Loads a list of related entities in the same request.
    /// </summary>
    /// <typeparam name="TProperty">The class of the related entities.</typeparam>
    /// <param name="navigation">
    /// The property to load, and what to load of it for each entity, such as
    /// <c>c => c.Orders!.Where(o => o.Total > 10).OrderByDescending(o => o.Id).Take(5)</c>. The calls can be <c>Where</c>,
    /// <c>OrderBy</c>, <c>OrderByDescending</c>, <c>ThenBy</c>, <c>ThenByDescending</c>, <c>Skip</c> and <c>Take</c>.
    /// </param>
    /// <returns>A set that loads the relationship, and that can go on with the related entities.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="navigation"/> does not name a relationship of the entity, calls anything else on it, or uses the
    /// entity itself in a condition or an order. Or another <c>Include</c> already filters, orders or limits the list.
    /// </exception>
    IOrmNavigationEntitySet<T, TProperty> Include<TProperty>(
        Expression<Func<T, IEnumerable<TProperty>?>> navigation)
        where TProperty : class, IOrmEntity<TProperty>;
}
