using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class UnitOfWork
{
    public required KeyValueClient Client { get; init; }

    /// <summary>
    /// Reads an entity.
    /// </summary>
    /// <param name="map">The class.</param>
    /// <param name="key">The stored key.</param>
    /// <param name="cancellationToken">The token to stop with.</param>
    /// <returns>The entity, or <see langword="null"/> when it is not stored.</returns>
    public ValueTask<object?> FindAsync(EntityMap map, EntityKey key, CancellationToken cancellationToken) => RunAsync(async () =>
    {
        KeyValueClientEntry? found;
        KeyValueConnection connection = await Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            found = await connection.GetAsync(KeyText.Encode(map.WriteKey(key)), cancellationToken).ConfigureAwait(false);
        }

        lock (Lock)
        {
            return found is { } stored ? Load(map, key, stored).Entity : null;
        }
    });

    /// <summary>
    /// Reads an entity and everything that is stored under it.
    /// </summary>
    /// <param name="map">The class.</param>
    /// <param name="key">The stored key.</param>
    /// <param name="cancellationToken">The token to stop with.</param>
    /// <returns>The entity, or <see langword="null"/> when it is not stored.</returns>
    public ValueTask<object?> FindWithChildrenAsync(EntityMap map, EntityKey key, CancellationToken cancellationToken)
    {
        lock (Lock)
        {
            // Nothing is stored under an entity that is new, and a removed one counts as gone.
            if (TryFind(map, key, out object? known) && (known is null || Entries[known].State == EntityState.Added))
            {
                return new ValueTask<object?>(known);
            }
        }

        return map.Children.Count == 0 ? FindAsync(map, key, cancellationToken) : RunAsync(async () =>
        {
            // The entity comes first. The keys under it go on with a slash, and a digit follows that in the order of the keys. One
            // request sees one state of the database, but it also returns what the order has in between, such as cart-1 for cart.
            string name = map.WriteKey(key);
            KeyValueScanRange range = new() { Start = KeyText.Encode(name), End = KeyText.Encode(name + "0") };
            IReadOnlyList<KeyValueClientEntry> found;
            KeyValueConnection connection = await Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                found = await connection.ScanAsync(range, cancellationToken).ConfigureAwait(false);
            }

            lock (Lock)
            {
                return Load(map, key, name, found)?.Entity;
            }
        });
    }

    private EntityEntry Load(EntityMap map, EntityKey key, KeyValueClientEntry stored)
    {
        EntityEntry entry = Load(map, key, map.Read(key, stored));
        entry.Stored = stored;
        return entry;
    }

    private EntityEntry? Load(EntityMap map, EntityKey key, string name, IReadOnlyList<KeyValueClientEntry> found)
    {
        Dictionary<string, EntityEntry> loaded = [];
        List<(EntityEntry Parent, EntityLink Link, EntityEntry Child)> children = [];
        foreach (KeyValueClientEntry stored in found)
        {
            if (KeyText.Decode(stored.Key) is not { } text)
            {
                continue;
            }

            if (text == name)
            {
                loaded.Add(text, Load(map, key, stored));
                continue;
            }

            // A parent comes before its children in the order of the keys. What fits nowhere is not in the model.
            foreach (EntityLink link in map.Children)
            {
                if (link.Target.FindParent(text, out string[] parts) is { } place && loaded.TryGetValue(place, out EntityEntry? parent) && parent.Map == link.Source)
                {
                    EntityEntry child = Load(link.Target, link.Target.ReadKey(parent.Key!.Value, parts), stored);
                    loaded.Add(text, child);
                    children.Add((parent, link, child));
                    break;
                }
            }
        }

        // All lists are complete now, also the empty ones.
        ILookup<(EntityEntry, EntityLink), EntityEntry> lists = children.ToLookup(child => (child.Parent, child.Link), child => child.Child);
        foreach (EntityEntry parent in loaded.Values)
        {
            foreach (EntityLink link in parent.Map.Links.Where(link => !link.IsOnSource))
            {
                Relate(parent, link, [.. lists[(parent, link)].OrderBy(child => child.Key!.Value, EntityKeyOrder.Instance).Select(child => child.Entity)]);
            }
        }

        return loaded.GetValueOrDefault(name);
    }

    private async partial ValueTask WriteAsync(SavePlan plan, CancellationToken cancellationToken)
    {
        if (plan.Writes.Count == 0)
        {
            return;
        }

        KeyValueWrite[] requests = [];
        try
        {
            KeyValueConnection connection = await Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                foreach (EntryWrite write in plan.Writes)
                {
                    // The entry that this context saw last can be an old one.
                    if (write.Current is { } current && (current.Stored is null || write.IsOutdated))
                    {
                        current.Stored = await connection.GetAsync(KeyText.Encode(write.Key), cancellationToken).ConfigureAwait(false)
                            ?? throw SaveException.Create(OrmErrorCode.NotFound, ErrorMessages.EntityNotFound, write.Map);
                        if (write.IsOutdated)
                        {
                            throw SaveException.Create(OrmErrorCode.Outdated, ErrorMessages.EntityOutdated, write.Map);
                        }
                    }
                }

                await EnsureParentsAsync(plan, connection, cancellationToken).ConfigureAwait(false);
                requests = [.. plan.Writes.Select(write => write.CreateRequest())];
                plan.Confirm(requests, await connection.WriteAsync(requests, cancellationToken).ConfigureAwait(false));
            }
        }
        catch (KeyValueClientException error)
        {
            throw SaveException.Create(error, plan.Writes, requests);
        }
    }

    // Nothing finds an entry any more when its parent is gone, and the database does not know about parents. Another program can
    // still come in between.
    private async ValueTask EnsureParentsAsync(SavePlan plan, KeyValueConnection connection, CancellationToken cancellationToken)
    {
        HashSet<string> written = [.. plan.Writes.Where(write => write.Written is not null).Select(write => write.Key)];
        Dictionary<string, EntityMap> removed = plan.Writes.Where(write => write.Written is null).ToDictionary(write => write.Key, write => write.Map);
        foreach (EntryWrite write in plan.Writes.Where(write => write.Current is null && write.Parent is not null).DistinctBy(write => write.Parent))
        {
            EntityMap parent = write.Map.Parent!.Target;
            if (removed.ContainsKey(write.Parent!))
            {
                throw SaveException.Create(OrmErrorCode.StillReferenced, ErrorMessages.EntityStillReferenced, parent);
            }

            if (!written.Contains(write.Parent!) && Keys.GetValueOrDefault((parent.Root, write.Map.GetParentKey(write.Written!.Key)))?.Stored is null
                && !await connection.ExistsAsync(KeyText.Encode(write.Parent!), cancellationToken).ConfigureAwait(false))
            {
                throw SaveException.Create(OrmErrorCode.ReferenceNotFound, ErrorMessages.ParentNotFound, write.Map);
            }
        }

        // The topmost of the removed entries leads to all the others.
        foreach (EntryWrite write in plan.Writes.Where(write => write.Written is null && write.Map.Children.Count > 0 && !removed.ContainsKey(write.Parent ?? "")))
        {
            KeyValueScanRange range = new() { Prefix = KeyText.Encode(write.Key + "/") };
            foreach (KeyValueClientEntry stored in await connection.ScanAsync(range, cancellationToken).ConfigureAwait(false))
            {
                if (KeyText.Decode(stored.Key) is { } text && !removed.ContainsKey(text) && write.Map.Children.FirstOrDefault(link
                    => link.Target.FindParent(text, out _) is { } parent && removed.GetValueOrDefault(parent) == link.Source) is { } left)
                {
                    throw SaveException.Create(OrmErrorCode.StillReferenced, ErrorMessages.EntityStillReferenced, left.Source);
                }
            }
        }
    }
}
