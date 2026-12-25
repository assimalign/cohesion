using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityMap
{
    /// <summary>
    /// Gets the label of the nodes, or the type of the edges.
    /// </summary>
    public required string Label { get; init; }

    /// <summary>
    /// Gets the edge with its ends, or <see langword="null"/> when the entities are nodes.
    /// </summary>
    public GraphEdge? Edge { get; init; }

    public partial string Place => Label;

    /// <summary>
    /// Creates the maps for the entities of a model.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="nodes">Its nodes.</param>
    /// <param name="edges">Its edges.</param>
    /// <param name="accessors">The access to the objects of each class.</param>
    /// <returns>The maps by their class.</returns>
    /// <exception cref="InvalidOperationException">The database has no property of the type of a value.</exception>
    public static IReadOnlyDictionary<Type, EntityMap> Create(IOrmModel model, IReadOnlyList<GraphNode> nodes, IReadOnlyList<GraphEdge> edges,
        IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        Dictionary<Type, EntityMap> maps = nodes.Select(node => CreateMap(node.Entity, node.Label, node.Properties, edge: null))
            .Concat(edges.Where(edge => edge.Entity is not null).Select(edge => CreateMap(edge.Entity!, edge.Name, edge.Properties, edge)))
            .ToDictionary(map => map.Entity.Type);
        Connect(model, maps);
        foreach (EntityLink link in maps.Values.SelectMany(map => map.Links))
        {
            link.SetEdge(edges.First(edge => edge.Has(link.Navigation)));
        }

        return maps;

        EntityMap CreateMap(IOrmEntityType entity, string label, IReadOnlyList<GraphProperty> properties, GraphEdge? edge)
        {
            EntityAccessor accessor = accessors[entity.Type];
            List<EntitySlot> slots = [.. entity.Values.Select((value, i) =>
            {
                OrmEntityMember member = accessor.Values[i];
                StoredType stored = StoredType.Find(member.StoredType!) ?? throw NotStored(entity, member);
                return new EntitySlot(entity.Type, value.Name, ValueMapping.Create(member, stored), value.IsRequired) { Label = label, Property = properties[i].Name };
            })];
            // The key of the related entity is only in its own node, so its own map converts it.
            slots.AddRange(entity.Navigations.Where(navigation => navigation.IsOnDependent).Select(reference
                => new EntitySlot(entity.Type, reference.Name, ValueMapping.Text, IsRequired: edge is not null)
                {
                    Label = label,
                    Property = edges.First(edge => edge.Has(reference)).Name,
                    Reference = reference
                }));
            return new EntityMap(entity, accessor, slots.AsReadOnly()) { Label = label, Edge = edge };
        }
    }

    public partial IReadOnlyList<object?> GetSentKey(EntityKey key) => [.. Key.Zip(key.Parts).SelectMany(part
        => Slots[part.First] is { Reference: { } reference } ? GetLink(reference).Target.GetSentReference(part.Second)
            : [Slots[part.First].Mapping.Stored.ToSent(part.Second)])];

    /// <summary>
    /// Forms the parameters for the key of the entity that a reference leads to.
    /// </summary>
    /// <param name="reference">The value of the reference.</param>
    /// <returns>The values in the form that the database takes.</returns>
    public IReadOnlyList<object?> GetSentReference(object reference) => GetSentKey(ReadReference(reference));

    public override string ToString() => $"{Accessor.Type.Name} in {Label}";

    private static InvalidOperationException NotStored(IOrmEntityType entity, OrmEntityMember member) => new(string.Format(CultureInfo.CurrentCulture,
        ErrorMessages.TypeNotStored, entity.Type.Name, member.Path, member.StoredType!.Name));
}
