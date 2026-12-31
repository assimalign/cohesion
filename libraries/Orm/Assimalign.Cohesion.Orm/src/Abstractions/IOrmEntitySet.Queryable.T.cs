using System.Linq;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Represents an entity set that LINQ can query. Only a database with a query language provides such a set.
/// </summary>
/// <typeparam name="T">The entity class.</typeparam>
public interface IOrmQueryableEntitySet<T> : IOrmEntitySet<T>, IQueryable<T> where T : class, IOrmEntity<T>
{
    /// <summary>
    /// Gets the provider, which reads the calls of LINQ and executes the queries of this set without blocking.
    /// </summary>
    new IOrmQueryProvider Provider { get; }
}
