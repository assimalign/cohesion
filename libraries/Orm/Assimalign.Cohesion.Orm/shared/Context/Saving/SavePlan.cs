using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Finds what changed in the entities of a context. Each database adds what it sends for it.
/// </summary>
/// <remarks>
/// The context and its entities stay as they are until <see cref="Accept"/>, so a failed save can be repeated.
/// </remarks>
internal sealed partial class SavePlan
{
    // The entities that lead to one which they did not lead to before.
    private readonly HashSet<EntityChange> _connected = [];

    public SavePlan(UnitOfWork work)
    {
        Work = work;
        // An entity that was only taken away from another one can turn out to be removed. A removed entity gets no new
        // relationships, so the changes are then found again without them.
        HashSet<object> removed = new(ReferenceEqualityComparer.Instance);
        EntityChange[] related;
        do
        {
            FindChanges(removed);
            related = [.. Changes.Values.Where(change => change.References.Count > 0 && change.State != EntityState.Removed)];
            Array.ForEach(related, change => change.Settle());
            removed.UnionWith(related.Where(change => change.State == EntityState.Removed).Select(change => change.Entity));
        }
        while (related.Any(change => change.State == EntityState.Removed && _connected.Contains(change)));

        Array.ForEach(related, change => change.SetForeignKeys());
        foreach (EntityChange change in Changes.Values)
        {
            change.Compare();
        }

        Complete();
        foreach (EntityChange change in Changes.Values.Where(change => change.IsChanged))
        {
            change.EnsureRequired();
        }

        EnsureNewKeys();
        // A removed entity gets no new relationships, but it can have left a list before.
        foreach (var pair in Pairs.Where(pair => pair.Value.IsAdded && (IsRemoved(pair.Key.Source) || IsRemoved(pair.Key.Target))))
        {
            Pairs.Remove(pair.Key);
        }

        static bool IsRemoved(EntityChange change) => change.State == EntityState.Removed;
    }

    public UnitOfWork Work { get; }

    /// <summary>
    /// Gets the entities that the context knows, and the new ones that they lead to.
    /// </summary>
    public Dictionary<object, EntityChange> Changes { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Gets the changed pairs of many-to-many relationships, each in the direction that the model declares, with the entity
    /// whose list changed.
    /// </summary>
    public Dictionary<(EntityLink Link, EntityChange Source, EntityChange Target), (bool IsAdded, EntityChange Owner)> Pairs { get; } = [];

    /// <summary>
    /// Takes over what the database has after the save: the entities know their stored values, and both sides of a
    /// changed relationship show it.
    /// </summary>
    /// <returns>The number of saved entities.</returns>
    public int Accept()
    {
        EntityChange[] removed = [.. Changes.Values.Where(change => change.State == EntityState.Removed)];
        EntityChange[] saved = [.. Changes.Values.Where(change => change.IsChanged && change.State != EntityState.Removed)];
        lock (Work.Lock)
        {
            Work.Forget(removed.Select(change => change.Entry));
            foreach (EntityChange change in saved)
            {
                change.Accept();
                Work.Entries.TryAdd(change.Entity, change.Entry);
                Work.Keys[(change.Map.Root, change.Key)] = change.Entry;
            }

            UpdateRelationships(saved, new HashSet<object>(removed.Select(change => change.Entity), ReferenceEqualityComparer.Instance));
        }

        return removed.Where(change => change.Entry.Key is not null).Concat(saved.Where(change => change.Written.Count > 0))
            .Union(Pairs.Values.Select(pair => pair.Owner)).Count();
    }

    private void FindChanges(HashSet<object> removed)
    {
        Changes.Clear();
        Pairs.Clear();
        _connected.Clear();
        Queue<EntityChange> queue = [];
        foreach (EntityEntry entry in Work.Entries.Values)
        {
            Note(entry);
        }

        while (queue.TryDequeue(out EntityChange? change))
        {
            foreach (EntityLink link in change.Map.Links.Where(link => link.Index >= 0))
            {
                CompareItems(change, link);
            }
        }

        EntityChange Note(EntityEntry entry)
        {
            EntityChange change = new(entry);
            if (removed.Contains(entry.Entity))
            {
                change.State = EntityState.Removed;
            }

            Changes.Add(entry.Entity, change);
            queue.Enqueue(change);
            return change;
        }

        void CompareItems(EntityChange change, EntityLink link)
        {
            // Two different entities can be equal, for example when the class is a record.
            ReferenceEqualityComparer same = ReferenceEqualityComparer.Instance;
            bool isKnown = change.Entry.Related.TryGetValue(link, out IReadOnlyList<object>? stored) || change.State != EntityState.Updated;
            stored ??= [];
            if (link.GetItems(change.Entity) is not { } current || current.SequenceEqual(stored, same))
            {
                return;
            }

            if (!isKnown && link.IsPair)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelatedListUnknown, link));
            }

            foreach (object item in stored.Except(current, same)!)
            {
                Release(change, link, Changes[item]);
            }

            // A removed entity gets no new relationships.
            foreach (object item in change.State == EntityState.Removed ? [] : current.Except(stored, same)!)
            {
                EntityMap map = link.Target.GetMap(item);
                _connected.Add(change);
                Connect(change, link, Changes.TryGetValue(item, out EntityChange? related) ? related
                    : isKnown ? Note(new EntityEntry(map, item, EntityState.Added))
                    : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelatedEntityUnknown,
                        link, link.Target.Accessor.Type.Name)));
            }
        }
    }

    private void Connect(EntityChange change, EntityLink link, EntityChange related)
    {
        if (link.IsPair)
        {
            SetPair(change, link, related, isAdded: true);
        }
        else if (link.IsOnSource)
        {
            change.Assign(link, related);
        }
        else if (related.State != EntityState.Removed)
        {
            related.Assign(related.Map.GetLink(link.Navigation.Inverse), change);
        }
    }

    private void Release(EntityChange change, EntityLink link, EntityChange related)
    {
        if (link.IsPair)
        {
            SetPair(change, link, related, isAdded: false);
        }
        else
        {
            var (dependent, reference, principal) = link.IsOnSource ? (change, link, related)
                : (related, related.Map.GetLink(link.Navigation.Inverse), change);
            if (dependent.State != EntityState.Removed)
            {
                dependent.Release(reference, principal);
            }
        }
    }

    private void SetPair(EntityChange owner, EntityLink link, EntityChange related, bool isAdded)
    {
        var pair = link.IsDeclared ? (link, owner, related) : (related.Map.GetLink(link.Navigation.Inverse), related, owner);
        if (!Pairs.TryAdd(pair, (isAdded, owner)) && Pairs[pair].IsAdded != isAdded)
        {
            // One side dropped what the other side added, so the row stays as it is.
            Pairs.Remove(pair);
        }
    }

    // The database finds a taken key too, but not the one of a part that shares the row of another entity.
    private void EnsureNewKeys()
    {
        HashSet<(EntityMap, EntityKey)> added = [];
        foreach (EntityChange change in Changes.Values.Where(change => change.State == EntityState.Added))
        {
            if (!added.Add((change.Map.Root, change.Key))
                || Work.Keys.TryGetValue((change.Map.Root, change.Key), out EntityEntry? stored) && Changes[stored.Entity].State != EntityState.Removed)
            {
                throw new SaveException(OrmErrorCode.AlreadyExists,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityAlreadyExists, change.Map.Accessor.Type.Name));
            }
        }
    }

    /// <summary>
    /// Adds what follows from where the database stores the entities, such as the removal of an entity that is stored inside
    /// a removed one. The keys and the written values are already known.
    /// </summary>
    partial void Complete();

    private void UpdateRelationships(IReadOnlyList<EntityChange> saved, HashSet<object> forgotten)
    {
        // A foreign key can change with the relationship on either side, or with its own property.
        Dictionary<(EntityEntry Entry, EntityLink Reference), EntityEntry?> moved = [];
        foreach (EntityChange change in saved)
        {
            foreach (EntityLink reference in change.Map.Links.Where(link => link.IsOnSource))
            {
                int slot = reference.SourceSlots[0];
                if (change.References.TryGetValue(reference, out EntityChange? related) || change.Written.Contains(slot))
                {
                    moved[(change.Entry, reference)] = related?.Entry
                        ?? (change.Row[slot] is { } key ? Work.Keys.GetValueOrDefault((reference.Target.Root, reference.Target.ReadReference(key))) : null);
                }
            }
        }

        if (moved.Count == 0 && Pairs.Count == 0 && forgotten.Count == 0 && saved.All(change => change.State == EntityState.Loaded))
        {
            return;
        }

        var pairs = Pairs.SelectMany(pair => new[]
        {
            (Place: (pair.Key.Source.Entry, pair.Key.Link), Item: pair.Key.Target.Entry, pair.Value.IsAdded),
            (Place: (pair.Key.Target.Entry, pair.Key.Target.Map.GetLink(pair.Key.Link.Navigation.Inverse)), Item: pair.Key.Source.Entry, pair.Value.IsAdded)
        }).ToArray();
        HashSet<((EntityEntry, EntityLink), EntityEntry)> left = [.. pairs.Where(pair => !pair.IsAdded).Select(pair => (pair.Place, pair.Item))];
        ILookup<(EntityEntry, EntityLink), object> came = moved.Where(move => move.Value is not null)
            .SelectMany(move => new[]
            {
                (Place: move.Key, Item: move.Value!),
                (Place: (move.Value!, move.Value!.Map.GetLink(move.Key.Reference.Navigation.Inverse)), Item: move.Key.Entry)
            })
            .Concat(pairs.Where(pair => pair.IsAdded).Select(pair => (pair.Place, pair.Item)))
            .ToLookup(change => change.Place, change => change.Item.Entity);

        foreach (EntityEntry entry in Work.Entries.Values)
        {
            foreach (EntityLink link in entry.Map.Links.Where(link => link.Index >= 0))
            {
                object[]? items = link.GetItems(entry.Entity);
                if ((items ?? entry.Related.GetValueOrDefault(link)) is { } current)
                {
                    object[] next = [.. current.Where(item => Stays(entry, link, item)).Union(came[(entry, link)], ReferenceEqualityComparer.Instance)!];
                    if (items is not null)
                    {
                        link.SetItems(entry.Entity, next);
                    }

                    entry.Related[link] = [.. next.Where(Work.Entries.ContainsKey)];
                }
            }
        }

        bool Stays(EntityEntry entry, EntityLink link, object item)
            => !Work.Entries.TryGetValue(item, out EntityEntry? other) ? !forgotten.Contains(item)
                : link.IsOnSource ? !moved.ContainsKey((entry, link))
                : link.IsPair ? !left.Contains(((entry, link), other))
                : !moved.TryGetValue((other, other.Map.GetLink(link.Navigation.Inverse)), out EntityEntry? related) || related == entry;
    }
}
