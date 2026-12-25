using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntitySource
{
    private EntitySource(QuerySelect select, EntityMap map, string? name = null, bool isOptional = false)
    {
        Select = select;
        Map = map;
        Name = name ?? select.Statement.AddName(map.Edge is null ? 'n' : 'e');
        IsOptional = isOptional;
    }

    /// <summary>
    /// Gets the name of the node or the edge.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the text for the node or the edge in a pattern.
    /// </summary>
    public string Pattern => string.Format(null, Map.Edge is null ? "({0}:{1})" : "[{0}:{1}]", Name, QueryStatement.Quote(Map.Label));

    public partial IReadOnlyList<ValueNode> Key => [.. Map.Key.SelectMany(slot
        => Map.Slots[slot].Reference is { } reference ? GetReference(Map.GetLink(reference)).Key : [GetValue(slot)])];

    public partial string Presence => Name;

    public static partial EntitySource Create(QuerySelect select, EntityMap map)
    {
        EntitySource entity = new(select, map);
        if (map.Edge is not { } edge)
        {
            select.Start(new GraphPath(entity, hasLeft: false));
            return entity;
        }

        EntityLink from = map.GetLink(edge.From);
        EntitySource start = new(select, from.Target);
        GraphPath path = new(start, hasLeft: true);
        path.TryAdd(entity.AddEnds(from, start));
        select.Start(path);
        return entity;
    }

    public partial ValueNode GetValue(int slot) => new($"{Name}.{QueryStatement.Quote(Map.Slots[slot].Property)}", Map.Slots[slot].Mapping)
    {
        CanBeNull = IsOptional || !Map.Slots[slot].IsRequired
    };

    public partial EntitySource GetReference(EntityLink link)
    {
        if (!References.TryGetValue(link, out EntitySource? source))
        {
            source = Follow(Select, link, isOptional: true);
            References.Add(link, source);
        }

        return source;
    }

    /// <summary>
    /// Finds the entities that a relationship of this node leads to.
    /// </summary>
    /// <param name="select">The query to add them to. It can be a nested one, which has this node as well.</param>
    /// <param name="link">The relationship.</param>
    /// <param name="isOptional">Whether the query keeps its rows when there is no related entity.</param>
    /// <returns>The related entities.</returns>
    public EntitySource Follow(QuerySelect select, EntityLink link, bool isOptional)
    {
        EntitySource start = new(select, Map, Name);
        EntitySource target = new(select, link.Target, isOptional: isOptional);
        GraphHop hop = link.Target.Edge is not null ? target.AddEnds(link.Inverse, start)
            : new GraphHop(start, $"[:{QueryStatement.Quote(link.EdgeType)}]", link.IsForward, target);
        if (!isOptional && !link.Inverse.IsCollection)
        {
            // The way back leads to the same node again.
            target.References.TryAdd(link.Inverse, start);
        }

        select.Add(new GraphClause($"{(isOptional ? "OPTIONAL " : "")}MATCH ({Name}){hop.Text}", target == hop.End ? [target.Name] : [target.Name, hop.End.Name])
        {
            IsMatch = !isOptional,
            Reference = isOptional ? hop : null
        });
        return target;
    }

    /// <summary>
    /// Gives an edge its two nodes, which are related entities of it.
    /// </summary>
    /// <param name="near">The relationship to the node before the edge.</param>
    /// <param name="start">This node.</param>
    /// <returns>The edge with the node behind it.</returns>
    private GraphHop AddEnds(EntityLink near, EntitySource start)
    {
        bool isForward = near.Navigation == Map.Edge!.From;
        EntityLink far = Map.GetLink(isForward ? Map.Edge.To : Map.Edge.From);
        EntitySource end = new(Select, far.Target);
        References.Add(near, start);
        References.Add(far, end);
        return new GraphHop(start, Pattern, isForward, end);
    }
}
