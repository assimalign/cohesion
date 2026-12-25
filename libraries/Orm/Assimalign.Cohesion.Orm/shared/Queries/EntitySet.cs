using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Finds and queries the entities of a class, and notes changes for the next save.
/// </summary>
/// <typeparam name="T">The entity class.</typeparam>
internal sealed class EntitySet<T> : NavigationQuery<T>, IOrmQuerySet<T>
    where T : class, IOrmEntity<T>
{
    public EntitySet(UnitOfWork work, EntityMap map)
        : base(work, map, [])
    {
    }

    public async ValueTask<T?> FindAsync(object[] keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        EntityKey key = Map.CreateKey(keys);
        return Work.TryFind(Map, key, out object? known) ? (T?)known
            : (await Work.QueryAsync<T>(Map, [new QueryStep.Find(key)], cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    public void Add(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Work.Add(Map, entity);
    }

    public void Update(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Work.Update(Map, entity);
    }

    public void Remove(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Work.Remove(Map, entity);
    }
}
