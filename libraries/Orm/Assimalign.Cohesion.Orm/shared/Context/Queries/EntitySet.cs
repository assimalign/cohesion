using System;
using System.Globalization;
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
internal sealed class EntitySet<T> : Query<T>, IOrmQuerySet<T>
    where T : class, IOrmEntity<T>
{
    public EntitySet(UnitOfWork work, EntityMap map)
        : base(work, map, [])
    {
    }

    public async ValueTask<T?> FindAsync(object[] keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Length != Map.Key.Count)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyCountDiffers,
                typeof(T).Name, Map.Key.Count, keys.Length), nameof(keys));
        }

        EntityKey key = EntityKey.Create([.. keys.Select(GetStored)], [.. Enumerable.Range(0, keys.Length)])
            ?? throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyMissing, typeof(T).Name), nameof(keys));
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

    private object? GetStored(object? value, int part)
    {
        // The property for a relationship can have another type than the key it refers to.
        ValueMapping mapping = Map.Entity.Key[part] is IOrmEntityNavigation reference
            ? Map.GetLink(reference) is var link ? link.Target.Slots[link.TargetSlots[0]].Mapping : null!
            : Map.Slots[Map.Key[part]].Mapping;
        return mapping.Type.IsInstanceOfType(value) ? mapping.ToStored is null ? value : mapping.ToStored(value!)
            : throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyTypeDiffers,
                part + 1, typeof(T).Name, mapping.Type.Name, value?.GetType().Name ?? "null"), "keys");
    }
}
