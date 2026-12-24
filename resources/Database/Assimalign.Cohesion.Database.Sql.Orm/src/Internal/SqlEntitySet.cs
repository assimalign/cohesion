using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Finds and queries the entities of a class, and notes changes for the next save.
/// </summary>
/// <typeparam name="T">The entity class.</typeparam>
internal sealed class SqlEntitySet<T> : SqlQuery<T>, IOrmQuerySet<T>
    where T : class, IOrmEntity<T>
{
    public SqlEntitySet(SqlContext context, SqlEntityMap map)
        : base(context, map, [])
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
        if (Context.Tracker.TryFind(Map, key, out object? known))
        {
            return (T?)known;
        }

        var found = await Context.QueryAsync<T>(new SqlQueryPlan(Map, [new SqlQueryStep.Find(key)]), cancellationToken).ConfigureAwait(false);
        return found.FirstOrDefault();
    }

    public void Add(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Context.Tracker.Add(Map, entity);
    }

    public void Update(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Context.Tracker.Update(Map, entity);
    }

    public void Remove(T entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Context.Tracker.Remove(Map, entity);
    }

    private object? GetStored(object? value, int part)
    {
        // The property for a relationship can have another type than the key it refers to.
        SqlMapping mapping = Map.Entity.Key[part] is IOrmEntityNavigation reference
            ? Map.Links.First(link => link.Navigation == reference) is var link ? link.Target.Slots[link.TargetSlots[0]].Mapping : null!
            : Map.Slots[Map.Key[part]].Mapping;
        return mapping.Type.IsInstanceOfType(value) ? mapping.ToStored is null ? value : mapping.ToStored(value!)
            : throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyTypeDiffers,
                part + 1, typeof(T).Name, mapping.Type.Name, value?.GetType().Name ?? "null"), "keys");
    }
}
