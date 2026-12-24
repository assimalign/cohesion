using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Remembers the entities of a context, so that a row is always the same object and a save finds what changed.
/// </summary>
internal sealed class SqlTracker
{
    /// <summary>
    /// Gets the lock for everything here. Queries of one context can run at the same time.
    /// </summary>
    public Lock Lock { get; } = new();

    public Dictionary<object, SqlEntry> Entries { get; } = new(ReferenceEqualityComparer.Instance);

    public Dictionary<(SqlEntityMap Map, EntityKey Key), SqlEntry> Keys { get; } = [];

    /// <summary>
    /// Gets the entity for a row. An entity that is already known keeps its values.
    /// </summary>
    /// <param name="map">The entity class.</param>
    /// <param name="row">The stored values with a complete key.</param>
    /// <returns>The known or new entity.</returns>
    public SqlEntry Load(SqlEntityMap map, object?[] row)
    {
        EntityKey key = EntityKey.Create(row, map.Key)!.Value;
        if (!Keys.TryGetValue((map, key), out SqlEntry? entry))
        {
            entry = new SqlEntry(map, map.Accessor.Create(row.AsSpan(0, map.Accessor.Values.Count)), row);
            Keys.Add((map, key), entry);
            Entries.Add(entry.Entity, entry);
        }

        return entry;
    }

    /// <summary>
    /// Fills a relationship with the entities that the database has for it, and keeps what the application changed there.
    /// </summary>
    /// <param name="entry">The entity that has the relationship.</param>
    /// <param name="link">The relationship.</param>
    /// <param name="related">The related entities in their order.</param>
    public void Relate(SqlEntry entry, SqlLink link, IReadOnlyList<object> related)
    {
        if (link.Index >= 0)
        {
            object? current = entry.Map.Accessor.GetNavigation(entry.Entity, link.Index);
            IReadOnlyList<object> stored = entry.Related.GetValueOrDefault(link, []);
            if (link.IsCollection)
            {
                // Two different entities can be equal, for example when the class is a record.
                ReferenceEqualityComparer same = ReferenceEqualityComparer.Instance;
                object[] items = current is IEnumerable known ? [.. known.Cast<object>()] : [.. stored];
                IList list = link.Target.Accessor.CreateList();
                foreach (object item in related.Except(stored.Except(items, same), same).Union(items.Except(stored, same), same))
                {
                    list.Add(item!);
                }

                entry.Map.Accessor.SetNavigation(entry.Entity, link.Index, list);
            }
            else if (current == stored.FirstOrDefault())
            {
                entry.Map.Accessor.SetNavigation(entry.Entity, link.Index, related.FirstOrDefault());
            }
        }

        entry.Related[link] = related;
    }
}
