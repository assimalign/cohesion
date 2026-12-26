using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

/// <summary>
/// Describes one thing that a save does with a node or an edge.
/// </summary>
/// <param name="Step">When it happens.</param>
/// <param name="Map">The class that an error names.</param>
/// <param name="Text">The clauses that do it.</param>
/// <param name="Values">The values for the clauses.</param>
internal sealed record GraphSaveRow(GraphSaveStep Step, EntityMap Map, string Text, object?[] Values)
{
    /// <summary>
    /// Gets a stored edge to look for at the node with the key <see cref="Values"/>: the texts of its own key, and its new values.
    /// The database reads all edges of a node to find one of them, so those of one node belong together.
    /// </summary>
    public (string[] Key, object?[] Values)? Edge { get; init; }

    /// <summary>
    /// Gets how much of a parameter the row takes.
    /// </summary>
    public (int Count, long Length) Size
    {
        get
        {
            object?[] values = Edge is { } edge ? [.. Values, .. edge.Key, .. edge.Values] : Values;
            return (values.Length + 2, values.Sum(value => value is string text ? Encoding.UTF8.GetByteCount(text) : 16L));
        }
    }

    /// <summary>
    /// Finds everything that a save does.
    /// </summary>
    /// <param name="plan">What changed.</param>
    /// <returns>The rows.</returns>
    public static IEnumerable<GraphSaveRow> Create(SavePlan plan)
        => plan.Changes.Values.Where(change => change.IsChanged && (change.State != EntityState.Removed || change.Entry.Key is not null))
            .SelectMany(change => change.Map.Edge is null ? CreateNode(change) : CreateEdge(change))
            .Concat(plan.Pairs.SelectMany(pair => CreatePair(pair.Key.Link, pair.Key.Source, pair.Key.Target, pair.Value.Owner, pair.Value.IsAdded)));

    private static IEnumerable<GraphSaveRow> CreateNode(EntityChange change)
    {
        EntityMap map = change.Map;
        object?[] key = [.. map.GetSentKey(change.Key)];
        string find = GraphSaveText.Find("n", map);
        int[] slots = [.. change.Written.Where(slot => map.Slots[slot].Reference is null && !map.Key.Contains(slot))];
        object?[] version = GetVersion(change);
        string? isCurrent = version.Length == 0 ? null : $"n.{GraphSaveText.GetName(map, map.Version!.Value)} = s[{key.Length + slots.Length}]";
        if (change.State == EntityState.Removed)
        {
            string check = isCurrent is null ? "" : GraphSaveText.Ensure(isCurrent, OrmErrorCode.Outdated) + " ";
            yield return new GraphSaveRow(GraphSaveStep.RemoveNodes, map,
                $"{find}{check}{GraphSaveText.Ensure("NOT EXISTS { (n)-[]-() }", OrmErrorCode.StillReferenced)} DELETE n", [.. key, .. version]);
        }
        else
        {
            string sets = string.Join(", ", slots.Select((slot, i)
                => GraphSaveText.Set($"n.{GraphSaveText.GetName(map, slot)}", $"s[{key.Length + i}]", slot == map.Version ? isCurrent : null)));
            string? text = change.State == EntityState.Added ? GraphSaveText.Merge("n", map) + (slots.Length > 0 ? $"ON CREATE SET {sets} " : "")
                    + $"ON MATCH SET n.{GraphSaveText.GetName(map, map.Key[0])} = {GraphSaveText.Fail(OrmErrorCode.AlreadyExists)}"
                : slots.Length > 0 ? $"{find}ON MATCH SET {sets}" : null;
            if (text is not null)
            {
                yield return new GraphSaveRow(GraphSaveStep.WriteNodes, map, text, [.. key, .. slots.Select(change.GetSent), .. version]);
            }
        }

        // A removed node loses all of its relationships, also those that were never loaded.
        foreach (EntityLink link in map.Links.Where(link => change.State == EntityState.Removed ? link.IsOnSource || link.IsPair
            : link.IsOnSource && change.Written.Contains(link.SourceSlots[0])))
        {
            // Another context can have given the node an edge that this one does not know.
            if (change.State != EntityState.Added)
            {
                yield return new GraphSaveRow(GraphSaveStep.RemoveEdges, map,
                    $"{find}MATCH {GraphSaveText.Connect("n", link, GraphSaveText.GetLabel(link.Target), "e")} DELETE e", key);
            }

            if (change.State != EntityState.Removed && change.Row[link.SourceSlots[0]] is { } reference)
            {
                yield return CreateConnection(change, link, link.Target.ReadReference(reference));
            }
        }
    }

    private static IEnumerable<GraphSaveRow> CreatePair(EntityLink link, EntityChange source, EntityChange target, EntityChange owner, bool isAdded)
    {
        // A removed node already loses all of its pairs.
        if (source.State == EntityState.Removed || target.State == EntityState.Removed)
        {
            yield break;
        }

        (link, target) = owner == source ? (link, target) : (target.Map.GetLink(link.Navigation.Inverse), source);
        // Another context can have stored an added pair too, and it should not be there twice.
        if (owner.State != EntityState.Added && target.State != EntityState.Added)
        {
            object?[] key = [.. owner.Map.GetSentKey(owner.Key)];
            string edge = GraphSaveText.GetEdge(key.Length, target.Map.Key.Select(slot => $"t.{GraphSaveText.GetName(target.Map, slot)}"));
            yield return new GraphSaveRow(GraphSaveStep.RemoveEdges, owner.Map, GraphSaveText.Find("n", owner.Map)
                + $"MATCH {GraphSaveText.Connect("n", link, "t" + GraphSaveText.GetLabel(target.Map), "e")} WHERE {edge} IS NOT NULL DELETE e", key)
            {
                Edge = ([.. target.Map.GetSentKey(target.Key).Select(GraphSaveText.GetText)], [])
            };
        }

        if (isAdded)
        {
            yield return CreateConnection(owner, link, target.Key);
        }
    }

    private static GraphSaveRow CreateConnection(EntityChange change, EntityLink link, EntityKey related)
    {
        object?[] key = [.. change.Map.GetSentKey(change.Key)];
        string text = GraphSaveText.Find("n", change.Map) + GraphSaveText.Find("t", link.Target, key.Length, OrmErrorCode.ReferenceNotFound)
            + $"INSERT {GraphSaveText.Connect("n", link, "t")}";
        if (!link.IsPair && !link.Inverse.IsCollection)
        {
            // The database does not know that only one node can have the edge of a one-to-one relationship.
            text += $" WITH DISTINCT t MATCH {GraphSaveText.Connect(GraphSaveText.GetLabel(change.Map), link, "t")} WITH t, COUNT(*) AS c "
                + GraphSaveText.Ensure("c = 1", OrmErrorCode.AlreadyExists);
        }

        return new GraphSaveRow(GraphSaveStep.WriteEdges, change.Map, text, [.. key, .. link.Target.GetSentKey(related)]);
    }

    private static IEnumerable<GraphSaveRow> CreateEdge(EntityChange change)
    {
        // An edge cannot get another end, so another edge has to take its place.
        bool isReplaced = change.State != EntityState.Added && change.Written.Any(slot => change.Map.Slots[slot].Reference is not null);
        if (change.State == EntityState.Removed || isReplaced)
        {
            yield return CreateStoredEdge(change, GraphSaveStep.RemoveEdges, []);
        }

        if (change.State == EntityState.Added || isReplaced)
        {
            yield return CreateNewEdge(change);
        }
        else if (change.State != EntityState.Removed && change.Written.Count > 0)
        {
            yield return CreateStoredEdge(change, GraphSaveStep.WriteEdges, change.Written);
        }
    }

    // Looks for a stored edge from one of its nodes, because an edge cannot be found by its key. When neither node is known,
    // the database has to read all edges of the type.
    private static GraphSaveRow CreateStoredEdge(EntityChange change, GraphSaveStep step, IReadOnlyList<int> written)
    {
        EntityMap map = change.Map;
        var ends = GetEnds(map);
        var start = ends.FirstOrDefault(end => change.GetStored(end.Slot) is { } stored && stored != EntityEntry.Unknown);
        object?[] key = start.Link is null ? [] : [.. start.Link.Target.GetSentReference(change.GetStored(start.Slot)!)];
        var parts = map.Key.Zip(change.Key.Parts).Where(part => start.Link is null || part.First != start.Slot).SelectMany(part
            => ends.FirstOrDefault(end => end.Slot == part.First) is { Link.Target: { } target } other
                ? target.Key.Zip(target.GetSentReference(part.Second), (slot, value) => (Name: $"{other.Name}.{GraphSaveText.GetName(target, slot)}", Value: value))
                : [(Name: $"e.{GraphSaveText.GetName(map, part.First)}", Value: map.Slots[part.First].Mapping.Stored.ToSent(part.Second))]).ToArray();
        string edge = GraphSaveText.GetEdge(key.Length, parts.Select(part => part.Name));
        object?[] version = GetVersion(change);
        // An edge that is not there is null, and the count below notices it.
        string? isCurrent = version.Length == 0 ? null : $"e IS NULL OR e.{GraphSaveText.GetName(map, map.Version!.Value)} = {edge}[{written.Count}]";
        string action = step == GraphSaveStep.RemoveEdges
            ? (isCurrent is null ? "" : GraphSaveText.Ensure(isCurrent, OrmErrorCode.Outdated) + " ") + "DELETE e"
            : $"SET {string.Join(", ", written.Select((slot, i) => GraphSaveText.Set($"e.{GraphSaveText.GetName(map, slot)}", $"{edge}[{i}]", slot == map.Version ? isCurrent : null)))}";
        return new GraphSaveRow(step, map, (start.Link is null ? "" : GraphSaveText.Find(start.Name, start.Link.Target))
            + $"OPTIONAL MATCH {Connect(ends, start.Name)} WHERE {edge} IS NOT NULL {action} WITH s, COUNT({ends.First(end => end != start).Name}) AS c "
            + GraphSaveText.Ensure($"c = s[{key.Length + 1}]", OrmErrorCode.NotFound), key)
        {
            Edge = ([.. parts.Select(part => GraphSaveText.GetText(part.Value))], [.. written.Select(change.GetSent), .. version])
        };
    }

    // The version that is stored when no other save came in between.
    private static object?[] GetVersion(EntityChange change)
        => change.Map.Version is { } version && change.State != EntityState.Added ? [change.Map.Slots[version].Mapping.Stored.ToSent(change.ExpectedVersion)] : [];

    private static GraphSaveRow CreateNewEdge(EntityChange change)
    {
        EntityMap map = change.Map;
        foreach (var (slot, value) in map.Slots.Index())
        {
            if (change.State != EntityState.Added && (value.Reference is null ? !map.Accessor.HasValue(change.Entity, slot) : change.Row[slot] == EntityEntry.Unknown))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EdgeValueUnknown, map.Accessor.Type.Name, value.Path));
            }
        }

        var ends = GetEnds(map);
        object?[][] keys = [.. ends.Select(end => end.Link.Target.GetSentReference(change.Row[end.Slot]!).ToArray())];
        int[] slots = [.. map.Slots.Index().Where(slot => slot.Item.Reference is null).Select(slot => slot.Index)];
        string properties = string.Join(", ", slots.Select((slot, i) => $"{GraphSaveText.GetName(map, slot)}: s[{keys.Sum(key => key.Length) + i}]"));
        string text = GraphSaveText.Find("a", ends[0].Link.Target, 0, OrmErrorCode.ReferenceNotFound)
            + GraphSaveText.Find("b", ends[1].Link.Target, keys[0].Length, OrmErrorCode.ReferenceNotFound)
            + $"INSERT (a)-[{GraphSaveText.GetLabel(map)}{(slots.Length > 0 ? $" {{{properties}}}" : "")}]->(b)";
        if (ends.FirstOrDefault(end => map.Key.Contains(end.Slot)) is { Link: not null } start)
        {
            // The database does not know the key, so the other edges of the node show whether it is taken. For a key without a
            // node, that would be all edges of the type.
            string others = string.Concat(map.Key.Where(slot => slot != start.Slot).Select((slot, i)
                => $", {ends.FirstOrDefault(end => end.Slot == slot).Name ?? $"e.{GraphSaveText.GetName(map, slot)} AS k{i}"}"));
            text += $" WITH DISTINCT {start.Name} MATCH {Connect(ends, start.Name)} WITH {start.Name}{others}, COUNT(*) AS c "
                + GraphSaveText.Ensure("c = 1", OrmErrorCode.AlreadyExists);
        }

        return new GraphSaveRow(GraphSaveStep.WriteEdges, map, text, [.. keys[0], .. keys[1], .. slots.Select(change.GetSent)]);
    }

    // Each edge runs from a to b.
    private static (string Name, EntityLink Link, int Slot)[] GetEnds(EntityMap map)
        => [.. new[] { (Name: "a", Link: map.GetLink(map.Edge!.From)), (Name: "b", Link: map.GetLink(map.Edge.To)) }.Select(end => (end.Name, end.Link, end.Link.SourceSlots[0]))];

    private static string Connect((string Name, EntityLink Link, int Slot)[] ends, string? known)
    {
        string[] nodes = [.. ends.Select(end => end.Name == known ? end.Name : end.Name + GraphSaveText.GetLabel(end.Link.Target))];
        return GraphSaveText.Connect(nodes[0], ends[1].Link, nodes[1], "e");
    }
}
