namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Represents an entity set that can be queried. Only a database with a query language provides such a set.
/// </summary>
/// <typeparam name="T">The entity class.</typeparam>
public interface IOrmQuerySet<T> : IOrmEntitySet<T>, IOrmNavigationQuery<T>
    where T : class, IOrmEntity<T>;
