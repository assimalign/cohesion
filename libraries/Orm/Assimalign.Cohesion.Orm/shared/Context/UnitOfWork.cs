using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Remembers the entities of a context, so that a stored entity is always the same object and a save finds what changed.
/// Each database adds how it reads and how it sends changes.
/// </summary>
internal sealed partial class UnitOfWork
{
    /// <summary>
    /// Gets the context, which names itself in an error.
    /// </summary>
    public required IOrmContext Context { get; init; }

    /// <summary>
    /// Gets the lock for everything here. Reads of one context can run at the same time.
    /// </summary>
    public Lock Lock { get; } = new();

    public Dictionary<object, EntityEntry> Entries { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Gets the entities that are stored.
    /// </summary>
    public Dictionary<(EntityMap Root, EntityKey Key), EntityEntry> Keys { get; } = [];

    /// <summary>
    /// Gets the new entities by the key that they had when they were added. It can have changed since.
    /// </summary>
    public Dictionary<(EntityMap Root, EntityKey Key), EntityEntry> Added { get; } = [];

    /// <summary>
    /// Gets the number of reads that are running.
    /// </summary>
    public int Reads { get; private set; }

    public bool IsSaving { get; private set; }

    public bool IsDisposed { get; set; }

    /// <summary>
    /// Reads from the database. Other reads can run at the same time, but a save has to wait for the end of all of them.
    /// </summary>
    /// <typeparam name="TResult">The type of the result.</typeparam>
    /// <param name="read">Sends the request and takes over its result.</param>
    /// <returns>The result.</returns>
    public async ValueTask<TResult> RunAsync<TResult>(Func<ValueTask<TResult>> read)
    {
        lock (Lock)
        {
            EnsureUsable();
            Reads++;
        }

        try
        {
            return await read().ConfigureAwait(false);
        }
        finally
        {
            lock (Lock)
            {
                Reads--;
            }
        }
    }

    /// <summary>
    /// Saves the changes. Nothing can be noted, loaded or saved while it runs.
    /// </summary>
    /// <param name="cancellationToken">The token to stop with.</param>
    /// <returns>The number of saved entities.</returns>
    public async ValueTask<int> SaveAsync(CancellationToken cancellationToken)
    {
        SavePlan plan;
        lock (Lock)
        {
            EnsureUsable();
            cancellationToken.ThrowIfCancellationRequested();
            plan = Reads > 0 ? throw new InvalidOperationException(ErrorMessages.QueryRunning) : new SavePlan(this);
            IsSaving = true;
        }

        try
        {
            // What a save writes does not depend on what it finds, so the database can take it again after a conflict.
            const int attempts = 10;
            for (int attempt = 1; !await TryWriteAsync(plan, attempt == attempts, cancellationToken).ConfigureAwait(false); attempt++)
            {
                await Task.Delay(Random.Shared.Next(5, 25 * attempt), cancellationToken).ConfigureAwait(false);
            }

            return plan.Accept();
        }
        finally
        {
            lock (Lock)
            {
                IsSaving = false;
            }
        }
    }

    public void Add(EntityMap map, object entity)
    {
        lock (Lock)
        {
            EnsureUsable();
            map = map.GetMap(entity);
            if (!Entries.TryGetValue(entity, out EntityEntry? entry))
            {
                entry = new EntityEntry(map, entity, EntityState.Added);
                Entries.Add(entity, entry);
                if (map.FindKey(entity) is { } key && Find(map, key)?.State != EntityState.Added)
                {
                    Added[(map.Root, key)] = entry;
                }
            }
            else if (entry.State == EntityState.Removed)
            {
                entry.Restore();
            }
            else if (entry.State != EntityState.Added)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityNotNew, map.Accessor.Type.Name));
            }
        }
    }

    public void Update(EntityMap map, object entity)
    {
        lock (Lock)
        {
            EnsureUsable();
            map = map.GetMap(entity);
            if (Entries.TryGetValue(entity, out EntityEntry? entry))
            {
                if (entry.State == EntityState.Removed)
                {
                    entry.Restore();
                }
            }
            else
            {
                EntityKey key = map.GetKey(entity);
                entry = new EntityEntry(map, entity, EntityState.Updated);
                if (!Keys.TryAdd((map.Root, key), entry))
                {
                    throw KnownTwice(map);
                }

                entry.SetStored(key, row: null);
                Entries.Add(entity, entry);
            }
        }
    }

    public void Remove(EntityMap map, object entity)
    {
        lock (Lock)
        {
            EnsureUsable();
            map = map.GetMap(entity);
            if (!Entries.TryGetValue(entity, out EntityEntry? entry))
            {
                EntityKey key = map.GetKey(entity);
                entry = Find(map, key);
                if (entry is null)
                {
                    entry = new EntityEntry(map, entity, EntityState.Removed);
                    entry.SetStored(key, row: null);
                    Keys.Add((map.Root, key), entry);
                    Entries.Add(entity, entry);
                }
                else if (entry.Map != map)
                {
                    throw KnownTwice(map);
                }
            }

            entry.State = EntityState.Removed;
        }
    }

    /// <summary>
    /// Finds an entity by its key as if everything noted was already saved.
    /// </summary>
    /// <param name="map">The entity class.</param>
    /// <param name="key">The stored key.</param>
    /// <param name="entity">The entity, or <see langword="null"/> when it is noted for removal or has another class.</param>
    /// <returns>Whether the context knows the key.</returns>
    public bool TryFind(EntityMap map, EntityKey key, out object? entity)
    {
        lock (Lock)
        {
            EnsureUsable();
            EntityEntry? entry = Find(map, key);
            entity = entry is null || entry.State == EntityState.Removed || !map.Family.Contains(entry.Map) ? null : entry.Entity;
            return entry is not null;
        }
    }

    /// <summary>
    /// Gets the entity for a stored one. An entity that is already known keeps its values.
    /// </summary>
    /// <param name="map">The class of the stored entity.</param>
    /// <param name="key">The stored key.</param>
    /// <param name="row">All stored values.</param>
    /// <returns>The known or new entity.</returns>
    /// <exception cref="InvalidOperationException">A required value is missing, or the entity is known with another class.</exception>
    public EntityEntry Load(EntityMap map, EntityKey key, object?[] row)
    {
        for (int i = 0; i < row.Length; i++)
        {
            if (row[i] is null && map.Slots[i] is { IsRequired: true } slot)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RequiredValueNotStored, slot, slot.Place));
            }
        }

        if (!Keys.TryGetValue((map.Root, key), out EntityEntry? entry))
        {
            entry = new EntityEntry(map, map.Accessor.Create(row.AsSpan(0, map.Accessor.Values.Count)), EntityState.Loaded);
            entry.SetStored(key, row);
            Keys.Add((map.Root, key), entry);
            Entries.Add(entry.Entity, entry);
        }

        return entry.Map == map ? entry : throw KnownTwice(map);
    }

    /// <summary>
    /// Fills both sides of a relationship with the entities that the database has for it, and keeps what the application changed
    /// there.
    /// </summary>
    /// <param name="parent">The entity that has the relationship.</param>
    /// <param name="link">The relationship.</param>
    /// <param name="related">The related entities in their order.</param>
    /// <exception cref="InvalidOperationException">The relationship leads to one entity, and the database has several.</exception>
    public void Relate(EntityEntry parent, EntityLink link, IReadOnlyList<object> related)
    {
        if (!link.IsCollection && related.Count > 1)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelatedRowRepeated,
                link, related.Count, link.Target.Place));
        }

        SetRelated(parent, link.Navigation, related);
        if (!link.Navigation.Inverse.IsCollection)
        {
            object[] parentOnly = [parent.Entity];
            foreach (object item in related)
            {
                SetRelated(Entries[item], link.Navigation.Inverse, parentOnly);
            }
        }
    }

    /// <summary>
    /// Forgets the entities that a save removed. None of the others is new after it.
    /// </summary>
    /// <param name="entries">The removed entities, also those that were never stored.</param>
    public void Forget(IEnumerable<EntityEntry> entries)
    {
        foreach (EntityEntry entry in entries)
        {
            Entries.Remove(entry.Entity);
            if (entry.Key is { } key)
            {
                Keys.Remove((entry.Map.Root, key));
            }
        }

        Added.Clear();
    }

    private static void SetRelated(EntityEntry entry, IOrmEntityNavigation navigation, IReadOnlyList<object> related)
    {
        EntityLink link = entry.Map.GetLink(navigation);
        if (link.Index >= 0)
        {
            // Two different entities can be equal, for example when the class is a record.
            ReferenceEqualityComparer same = ReferenceEqualityComparer.Instance;
            IReadOnlyList<object> stored = entry.Related.GetValueOrDefault(link, []);
            IReadOnlyList<object> current = link.GetItems(entry.Entity) ?? stored;
            if (current.SequenceEqual(stored, same))
            {
                link.SetItems(entry.Entity, related);
            }
            else if (link.IsCollection)
            {
                link.SetItems(entry.Entity, [.. related.Except(stored.Except(current, same), same).Union(current.Except(stored, same), same)!]);
            }
        }

        entry.Related[link] = related;
    }

    private static InvalidOperationException KnownTwice(EntityMap map)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityKnownTwice, map.Accessor.Type.Name));

    private EntityEntry? Find(EntityMap map, EntityKey key)
        => Added.TryGetValue((map.Root, key), out EntityEntry? added) && added.State == EntityState.Added && key.Equals(added.Map.FindKey(added.Entity)) ? added
            : Keys.GetValueOrDefault((map.Root, key));

    private void EnsureUsable()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, Context);
        if (IsSaving)
        {
            throw new InvalidOperationException(ErrorMessages.SaveRunning);
        }
    }

    private async ValueTask<bool> TryWriteAsync(SavePlan plan, bool isLast, CancellationToken cancellationToken)
    {
        try
        {
            await WriteAsync(plan, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SaveException error) when (error.Code == OrmErrorCode.Conflict && !isLast)
        {
            return false;
        }
    }

    /// <summary>
    /// Sends the changes, of which the database stores all or none.
    /// </summary>
    /// <param name="plan">The changes.</param>
    /// <param name="cancellationToken">The token to stop with.</param>
    /// <returns>A task for the end of it.</returns>
    /// <exception cref="SaveException">The changes are not stored, or it is not known whether they are.</exception>
    private partial ValueTask WriteAsync(SavePlan plan, CancellationToken cancellationToken);
}
