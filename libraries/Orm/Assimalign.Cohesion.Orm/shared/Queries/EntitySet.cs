using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Finds and queries the entities of a class, and notes changes for the next save.
/// </summary>
/// <remarks>
/// A query on the set is one of these too, as long as its results are the entities. So it can include a relationship at any place.
/// </remarks>
/// <typeparam name="T">The entity class.</typeparam>
internal class EntitySet<T> : EntityQuery<T>, IOrmNavigationEntitySet<T>
    where T : class, IOrmEntity<T>
{
    public EntitySet(UnitOfWork work, EntityMap map)
        : base(new EntityQueryProvider(work, map, (queries, expression) => new EntitySet<T>(queries, expression)))
    {
    }

    public EntitySet(EntityQueryProvider queries, Expression expression)
        : base(queries, expression)
    {
    }

    public IOrmNavigationEntitySet<T, TProperty> Include<TProperty>(Expression<Func<T, TProperty?>> navigation)
        where TProperty : class, IOrmEntity<TProperty>
        => AddInclude<TProperty>([], navigation);

    public IOrmNavigationEntitySet<T, TProperty> Include<TProperty>(Expression<Func<T, IEnumerable<TProperty>?>> navigation)
        where TProperty : class, IOrmEntity<TProperty>
        => AddInclude<TProperty>([], navigation);

    public async ValueTask<T?> FindAsync(object[] keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        EntityKey key = Queries.Map.CreateKey(keys);

        // The query can leave out an entity that the context knows, or load more of it.
        return Expression is ConstantExpression && Queries.Work.TryFind(Queries.Map, key, out object? known) ? (T?)known
            : (await Queries.FindAsync<T>(Expression, key, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    public void Add(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Queries.Work.Add(Queries.Map, entity);
    }

    public void Update(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Queries.Work.Update(Queries.Map, entity);
    }

    public void Remove(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Queries.Work.Remove(Queries.Map, entity);
    }

    /// <summary>
    /// Loads a relationship of the entity, or of one that the query loads with it.
    /// </summary>
    /// <typeparam name="TProperty">The class of the related entities.</typeparam>
    /// <param name="path">The relationships that lead to the entity with the wanted one.</param>
    /// <param name="navigation">The property, and the calls on it.</param>
    /// <returns>The query that goes on with the related entities.</returns>
    protected EntitySet<T, TProperty> AddInclude<TProperty>(EntityLink[] path, LambdaExpression navigation)
        where TProperty : class, IOrmEntity<TProperty>
    {
        ArgumentNullException.ThrowIfNull(navigation);
        return new EntitySet<T, TProperty>(Queries, Queries.Include(Expression, path, navigation));
    }
}
