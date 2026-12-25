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
        EntityKey key = CreateKey(Map, keys);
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

    private static EntityKey CreateKey(EntityMap map, object?[] keys)
    {
        if (keys.Length != map.Key.Count)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyCountDiffers,
                map.Accessor.Type.Name, map.Key.Count, keys.Length), nameof(keys));
        }

        return EntityKey.Create([.. keys.Select(GetStored)], [.. Enumerable.Range(0, keys.Length)])
            ?? throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyMissing, map.Accessor.Type.Name), nameof(keys));

        object? GetStored(object? value, int part)
        {
            // A relationship takes the key of the related entity. The property for it can have another type.
            (EntityMap owner, int index) = (map, part);
            while (owner.Entity.Key[index] is IOrmEntityNavigation reference)
            {
                (owner, index) = (owner.GetLink(reference).Target, 0);
                if (owner.Key.Count > 1)
                {
                    return value is object[] parts ? CreateKey(owner, parts) : throw TypeDiffers(typeof(object[]));
                }
            }

            ValueMapping mapping = owner.Slots[owner.Key[index]].Mapping;
            return !mapping.Type.IsInstanceOfType(value) ? throw TypeDiffers(mapping.Type) : mapping.ToStored is null ? value : mapping.ToStored(value!);

            ArgumentException TypeDiffers(Type expected) => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyTypeDiffers,
                part + 1, map.Accessor.Type.Name, expected.Name, value?.GetType().Name ?? "null"), nameof(keys));
        }
    }
}
