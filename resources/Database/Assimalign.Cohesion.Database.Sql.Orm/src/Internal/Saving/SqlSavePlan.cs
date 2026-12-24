using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Finds what changed in the entities of a context, and what to send for it.
/// </summary>
/// <remarks>
/// The context and its entities stay as they are until <see cref="Accept"/>, so a failed save can be repeated.
/// </remarks>
internal sealed class SqlSavePlan
{
    public SqlSavePlan(SqlTracker tracker)
    {
        Tracker = tracker;
        FindChanges();
        SqlEntityChange[] saved = [.. Changes.Values.Where(change => change.State != SqlEntryState.Removed)];
        Array.ForEach(saved, change => change.Settle());
        Array.ForEach(saved, change => change.SetForeignKeys());
        foreach (SqlEntityChange change in Changes.Values)
        {
            change.Compare();
        }

        RemoveParts();
        EnsureNewKeys();
        foreach (var pair in Pairs.Keys.Where(pair => pair.Source.State == SqlEntryState.Removed || pair.Target.State == SqlEntryState.Removed))
        {
            Pairs.Remove(pair);
        }

        Statements = SqlSaveStatement.Create(SqlRowPlan.Create(Changes.Values, Pairs));
    }

    public SqlTracker Tracker { get; }

    /// <summary>
    /// Gets the entities that the context knows, and the new ones that they lead to.
    /// </summary>
    public Dictionary<object, SqlEntityChange> Changes { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Gets the changed pairs of many-to-many relationships, each in one direction only, with the entity whose list changed.
    /// </summary>
    public Dictionary<(SqlLink Link, SqlEntityChange Source, SqlEntityChange Target), (bool IsAdded, SqlEntityChange Owner)> Pairs { get; } = [];

    public IReadOnlyList<SqlSaveStatement> Statements { get; }

    /// <summary>
    /// Takes over what the database has after the save: the entities know their stored values, and both sides of a
    /// changed relationship show it.
    /// </summary>
    /// <returns>The number of saved entities.</returns>
    public int Accept()
    {
        SqlEntityChange[] removed = [.. Changes.Values.Where(change => change.State == SqlEntryState.Removed)];
        SqlEntityChange[] saved = [.. Changes.Values.Where(change => change.State is SqlEntryState.Added or SqlEntryState.Updated
            || change.State == SqlEntryState.Loaded && (change.Written.Count > 0 || change.References.Count > 0))];
        lock (Tracker.Lock)
        {
            Tracker.Forget(removed.Select(change => change.Entry));
            foreach (SqlEntityChange change in saved)
            {
                change.Accept();
                Tracker.Entries.TryAdd(change.Entity, change.Entry);
                Tracker.Keys[(change.Map, change.Key)] = change.Entry;
            }

            UpdateRelationships(saved, new HashSet<object>(removed.Select(change => change.Entity), ReferenceEqualityComparer.Instance));
        }

        return removed.Where(change => change.Entry.Key is not null).Concat(saved.Where(change => change.Written.Count > 0))
            .Union(Pairs.Values.Select(pair => pair.Owner)).Count();
    }

    private void FindChanges()
    {
        Queue<SqlEntityChange> queue = [];
        foreach (SqlEntry entry in Tracker.Entries.Values)
        {
            Note(entry);
        }

        while (queue.TryDequeue(out SqlEntityChange? change))
        {
            foreach (SqlLink link in change.Map.Links.Where(link => link.Index >= 0))
            {
                CompareItems(change, link);
            }
        }

        SqlEntityChange Note(SqlEntry entry)
        {
            SqlEntityChange change = new(entry);
            Changes.Add(entry.Entity, change);
            queue.Enqueue(change);
            return change;
        }

        void CompareItems(SqlEntityChange change, SqlLink link)
        {
            // Two different entities can be equal, for example when the class is a record.
            ReferenceEqualityComparer same = ReferenceEqualityComparer.Instance;
            bool isKnown = change.Entry.Related.TryGetValue(link, out IReadOnlyList<object>? stored) || change.State != SqlEntryState.Updated;
            stored ??= [];
            if (link.GetItems(change.Entity) is not { } current || current.SequenceEqual(stored, same))
            {
                return;
            }

            if (!isKnown && link.Join is not null)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelatedListUnknown, link));
            }

            foreach (object item in stored.Except(current, same)!)
            {
                Release(change, link, Changes[item]);
            }

            // A removed entity gets no new relationships.
            foreach (object item in change.State == SqlEntryState.Removed ? [] : current.Except(stored, same)!)
            {
                link.Target.EnsureClass(item);
                Connect(change, link, Changes.TryGetValue(item, out SqlEntityChange? related) ? related
                    : isKnown ? Note(new SqlEntry(link.Target, item, SqlEntryState.Added))
                    : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelatedEntityUnknown,
                        link, link.Target.Accessor.Type.Name)));
            }
        }
    }

    private void Connect(SqlEntityChange change, SqlLink link, SqlEntityChange related)
    {
        if (link.Join is not null)
        {
            SetPair(change, link, related, isAdded: true);
        }
        else if (link.IsOnSource)
        {
            change.Assign(link, related);
        }
        else if (related.State != SqlEntryState.Removed)
        {
            related.Assign(link.Inverse, change);
        }
    }

    private void Release(SqlEntityChange change, SqlLink link, SqlEntityChange related)
    {
        if (link.Join is not null)
        {
            SetPair(change, link, related, isAdded: false);
        }
        else
        {
            var (dependent, reference, principal) = link.IsOnSource ? (change, link, related) : (related, link.Inverse, change);
            if (dependent.State != SqlEntryState.Removed)
            {
                dependent.Release(reference, principal);
            }
        }
    }

    private void SetPair(SqlEntityChange owner, SqlLink link, SqlEntityChange related, bool isAdded)
    {
        var pair = link.Join!.ForeignKeys[0].Navigation == link.Navigation ? (link, owner, related) : (link.Inverse, related, owner);
        if (!Pairs.TryAdd(pair, (isAdded, owner)) && Pairs[pair].IsAdded != isAdded)
        {
            // One side dropped what the other side added, so the row stays as it is.
            Pairs.Remove(pair);
        }
    }

    // The database finds a taken key too, but not the one of a part that shares the row of another entity.
    private void EnsureNewKeys()
    {
        HashSet<(SqlEntityMap, EntityKey)> added = [];
        foreach (SqlEntityChange change in Changes.Values.Where(change => change.State == SqlEntryState.Added))
        {
            if (!added.Add((change.Map, change.Key))
                || Tracker.Keys.TryGetValue((change.Map, change.Key), out SqlEntry? stored) && Changes[stored.Entity].State != SqlEntryState.Removed)
            {
                throw new SqlSaveException(OrmErrorCode.AlreadyExists,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityAlreadyExists, change.Map.Accessor.Type.Name));
            }
        }
    }

    // A part goes with the row that it shares, unless it belongs to the entity that gets the row next.
    private void RemoveParts()
    {
        HashSet<(SqlEntryState, int, EntityKey)> owners = [.. Changes.Values.Where(change => !change.Map.IsPart)
            .Select(change => (change.State, change.Map.Table.Place, change.Key))];
        foreach (SqlEntityChange change in Changes.Values.Where(change => change.Map.IsPart && change.State != SqlEntryState.Removed))
        {
            bool isKept = change.State == SqlEntryState.Added ? owners.Contains((SqlEntryState.Added, change.Map.Table.Place, change.Key))
                : change.References.Values.Any(related => related?.State == SqlEntryState.Added);
            if (!isKept && owners.Contains((SqlEntryState.Removed, change.Map.Table.Place, change.Key)))
            {
                change.State = SqlEntryState.Removed;
            }
        }
    }

    private void UpdateRelationships(IReadOnlyList<SqlEntityChange> saved, HashSet<object> forgotten)
    {
        // A foreign key can change with the relationship on either side, or with its own property.
        Dictionary<(SqlEntry Entry, SqlLink Reference), SqlEntry?> moved = [];
        foreach (SqlEntityChange change in saved)
        {
            foreach (SqlLink reference in change.Map.Links.Where(link => link.IsOnSource))
            {
                int slot = reference.SourceSlots[0];
                if (change.References.TryGetValue(reference, out SqlEntityChange? related) || change.Written.Contains(slot))
                {
                    moved[(change.Entry, reference)] = related?.Entry
                        ?? (change.Row[slot] is { } key ? Tracker.Keys.GetValueOrDefault((reference.Target, new EntityKey(key))) : null);
                }
            }
        }

        var pairs = Pairs.SelectMany(pair => new[]
        {
            (Place: (pair.Key.Source.Entry, pair.Key.Link), Item: pair.Key.Target.Entry, pair.Value.IsAdded),
            (Place: (pair.Key.Target.Entry, pair.Key.Link.Inverse), Item: pair.Key.Source.Entry, pair.Value.IsAdded)
        }).ToArray();
        HashSet<((SqlEntry, SqlLink), SqlEntry)> left = [.. pairs.Where(pair => !pair.IsAdded).Select(pair => (pair.Place, pair.Item))];
        ILookup<(SqlEntry, SqlLink), object> came = moved.Where(move => move.Value is not null)
            .SelectMany(move => new[] { (Place: move.Key, Item: move.Value!), (Place: (move.Value!, move.Key.Reference.Inverse), Item: move.Key.Entry) })
            .Concat(pairs.Where(pair => pair.IsAdded).Select(pair => (pair.Place, pair.Item)))
            .ToLookup(change => change.Place, change => change.Item.Entity);

        foreach (SqlEntry entry in Tracker.Entries.Values)
        {
            foreach (SqlLink link in entry.Map.Links.Where(link => link.Index >= 0))
            {
                object[]? items = link.GetItems(entry.Entity);
                if ((items ?? entry.Related.GetValueOrDefault(link)) is { } current)
                {
                    object[] next = [.. current.Where(item => Stays(entry, link, item)).Union(came[(entry, link)], ReferenceEqualityComparer.Instance)!];
                    if (items is not null)
                    {
                        link.SetItems(entry.Entity, next);
                    }

                    entry.Related[link] = [.. next.Where(Tracker.Entries.ContainsKey)];
                }
            }
        }

        bool Stays(SqlEntry entry, SqlLink link, object item)
            => !Tracker.Entries.TryGetValue(item, out SqlEntry? other) ? !forgotten.Contains(item)
                : link.IsOnSource ? !moved.ContainsKey((entry, link))
                : link.Join is not null ? !left.Contains(((entry, link), other))
                : !moved.TryGetValue((other, link.Inverse), out SqlEntry? related) || related == entry;
    }
}
