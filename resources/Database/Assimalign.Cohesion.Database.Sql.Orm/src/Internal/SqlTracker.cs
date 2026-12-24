using System;
using System.Collections.Generic;
using System.Globalization;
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

    /// <summary>
    /// Gets the entities that are stored.
    /// </summary>
    public Dictionary<(SqlEntityMap Map, EntityKey Key), SqlEntry> Keys { get; } = [];

    /// <summary>
    /// Gets the new entities by the key that they had when they were added. It can have changed since.
    /// </summary>
    public Dictionary<(SqlEntityMap Map, EntityKey Key), SqlEntry> Added { get; } = [];

    /// <summary>
    /// Gets the number of queries that are running.
    /// </summary>
    public int Queries { get; private set; }

    public bool IsSaving { get; private set; }

    /// <summary>
    /// Notes that a query runs. Others can run at the same time, but a save has to wait for the end of all of them.
    /// </summary>
    public void BeginQuery()
    {
        lock (Lock)
        {
            EnsureNotSaving();
            Queries++;
        }
    }

    public void EndQuery()
    {
        lock (Lock)
        {
            Queries--;
        }
    }

    /// <summary>
    /// Finds what to save. Nothing can be noted, loaded or saved until <see cref="EndSave"/>.
    /// </summary>
    /// <returns>The changes.</returns>
    public SqlSavePlan BeginSave()
    {
        lock (Lock)
        {
            EnsureNotSaving();
            SqlSavePlan plan = Queries > 0 ? throw new InvalidOperationException(ErrorMessages.QueryRunning) : new SqlSavePlan(this);
            IsSaving = true;
            return plan;
        }
    }

    public void EndSave()
    {
        lock (Lock)
        {
            IsSaving = false;
        }
    }

    public void Add(SqlEntityMap map, object entity)
    {
        lock (Lock)
        {
            EnsureNotSaving();
            map.EnsureClass(entity);
            if (!Entries.TryGetValue(entity, out SqlEntry? entry))
            {
                entry = new SqlEntry(map, entity, SqlEntryState.Added);
                Entries.Add(entity, entry);
                if (map.FindKey(entity) is { } key && Find(map, key)?.State != SqlEntryState.Added)
                {
                    Added[(map, key)] = entry;
                }
            }
            else if (entry.State == SqlEntryState.Removed)
            {
                entry.Restore();
            }
            else if (entry.State != SqlEntryState.Added)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityNotNew, map.Accessor.Type.Name));
            }
        }
    }

    public void Update(SqlEntityMap map, object entity)
    {
        lock (Lock)
        {
            EnsureNotSaving();
            map.EnsureClass(entity);
            if (Entries.TryGetValue(entity, out SqlEntry? entry))
            {
                if (entry.State == SqlEntryState.Removed)
                {
                    entry.Restore();
                }
            }
            else
            {
                EntityKey key = map.GetKey(entity);
                entry = new SqlEntry(map, entity, SqlEntryState.Updated);
                if (!Keys.TryAdd((map, key), entry))
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityKnownTwice, map.Accessor.Type.Name));
                }

                entry.SetStored(key, row: null);
                Entries.Add(entity, entry);
            }
        }
    }

    public void Remove(SqlEntityMap map, object entity)
    {
        lock (Lock)
        {
            EnsureNotSaving();
            map.EnsureClass(entity);
            if (!Entries.TryGetValue(entity, out SqlEntry? entry))
            {
                EntityKey key = map.GetKey(entity);
                entry = Find(map, key);
                if (entry is null)
                {
                    entry = new SqlEntry(map, entity, SqlEntryState.Removed);
                    entry.SetStored(key, row: null);
                    Keys.Add((map, key), entry);
                    Entries.Add(entity, entry);
                }
            }

            entry.State = SqlEntryState.Removed;
        }
    }

    /// <summary>
    /// Finds an entity by its key as if everything noted was already saved.
    /// </summary>
    /// <param name="map">The entity class.</param>
    /// <param name="key">The stored key.</param>
    /// <param name="entity">The entity, or <see langword="null"/> when it is noted for removal.</param>
    /// <returns>Whether the context knows the entity.</returns>
    public bool TryFind(SqlEntityMap map, EntityKey key, out object? entity)
    {
        lock (Lock)
        {
            SqlEntry? entry = Find(map, key);
            entity = entry is null || entry.State == SqlEntryState.Removed ? null : entry.Entity;
            return entry is not null;
        }
    }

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
            entry = new SqlEntry(map, map.Accessor.Create(row.AsSpan(0, map.Accessor.Values.Count)), SqlEntryState.Loaded);
            entry.SetStored(key, row);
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
            // Two different entities can be equal, for example when the class is a record.
            ReferenceEqualityComparer same = ReferenceEqualityComparer.Instance;
            IReadOnlyList<object> stored = entry.Related.GetValueOrDefault(link, []);
            IReadOnlyList<object> current = link.GetItems(entry.Entity) ?? stored;
            if (link.IsCollection)
            {
                link.SetItems(entry.Entity, [.. related.Except(stored.Except(current, same), same).Union(current.Except(stored, same), same)!]);
            }
            else if (current.SequenceEqual(stored, same))
            {
                link.SetItems(entry.Entity, related);
            }
        }

        entry.Related[link] = related;
    }

    /// <summary>
    /// Forgets the entities that a save removed. None of the others is new after it.
    /// </summary>
    /// <param name="entries">The removed entities, also those that were never stored.</param>
    public void Forget(IEnumerable<SqlEntry> entries)
    {
        foreach (SqlEntry entry in entries)
        {
            Entries.Remove(entry.Entity);
            if (entry.Key is { } key)
            {
                Keys.Remove((entry.Map, key));
            }
        }

        Added.Clear();
    }

    private SqlEntry? Find(SqlEntityMap map, EntityKey key)
        => Added.TryGetValue((map, key), out SqlEntry? added) && added.State == SqlEntryState.Added && key.Equals(map.FindKey(added.Entity)) ? added
            : Keys.GetValueOrDefault((map, key));

    private void EnsureNotSaving()
    {
        if (IsSaving)
        {
            throw new InvalidOperationException(ErrorMessages.SaveRunning);
        }
    }
}
