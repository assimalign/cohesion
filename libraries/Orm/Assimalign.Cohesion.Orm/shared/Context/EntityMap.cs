using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Describes what is stored of an entity: its values, and the entities it leads to. Each database adds where they are.
/// </summary>
/// <remarks>
/// The stored values have the indexes of the generated members. The foreign keys without a property follow them.
/// </remarks>
internal sealed partial class EntityMap
{
    private EntityMap(IOrmEntityType entity, EntityAccessor accessor, IReadOnlyList<EntitySlot> slots)
    {
        Entity = entity;
        Accessor = accessor;
        Slots = slots;
        Root = this;
        Key = [.. entity.Key.Select(part => part is IOrmEntityNavigation reference ? FindForeignKey(reference)
            : slots.Index().First(slot => slot.Item.Path == part.Name).Index)];
    }

    public IOrmEntityType Entity { get; }

    public EntityAccessor Accessor { get; }

    public IReadOnlyList<EntitySlot> Slots { get; }

    public IReadOnlyList<int> Key { get; }

    /// <summary>
    /// Gets the relationships in both directions, properties first and in the order of their indexes.
    /// </summary>
    public IReadOnlyList<EntityLink> Links { get; private set; } = [];

    /// <summary>
    /// Gets the topmost class that this one is stored with. A key belongs to one entity of all the classes below it.
    /// </summary>
    public EntityMap Root { get; private set; }

    /// <summary>
    /// Gets this class and the derived ones that are stored with it.
    /// </summary>
    public IReadOnlyList<EntityMap> Family { get; private set; } = [];

    /// <summary>
    /// Gets where the entities are stored, for an error message.
    /// </summary>
    public partial string Place { get; }

    public int FindForeignKey(IOrmEntityNavigation reference) => Slots.Index().First(slot => slot.Item.Reference == reference).Index;

    public EntityLink GetLink(IOrmEntityNavigation navigation) => Links.First(link => link.Navigation == navigation);

    /// <summary>
    /// Finds a relationship by the name of its property.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns>The relationship, or <see langword="null"/> when no property of this name leads to another entity.</returns>
    public EntityLink? FindLink(string name) => Links.FirstOrDefault(link => link.Index >= 0 && link.Navigation.Name == name);

    /// <summary>
    /// Finds a stored value by the path of its property.
    /// </summary>
    /// <param name="path">The path, such as <c>Info.Surname</c>.</param>
    /// <returns>Its index, or <see langword="null"/> when the path leads to something else.</returns>
    public int? FindValue(string path)
        => Enumerable.Range(0, Accessor.Values.Count).Where(slot => Slots[slot].Path == path).Select(slot => (int?)slot).FirstOrDefault();

    /// <summary>
    /// Gets the stored values of a value object.
    /// </summary>
    /// <param name="path">The path of the value object.</param>
    /// <returns>Their indexes, or none when the path leads to something else.</returns>
    public IEnumerable<int> GetValues(string path)
        => Enumerable.Range(0, Accessor.Values.Count).Where(slot => Slots[slot].Path.StartsWith(path + ".", StringComparison.Ordinal));

    /// <summary>
    /// Reads the stored values of an entity.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The values in the order of <see cref="Slots"/>. A foreign key without a property has none.</returns>
    public object?[] Read(object entity)
    {
        object?[] row = new object?[Slots.Count];
        Accessor.GetValues(entity, row.AsSpan(0, Accessor.Values.Count));
        SetKind(entity, row);
        return row;
    }

    /// <summary>
    /// Reads the key of an entity. A related entity counts more than the property for its key.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The stored key, or <see langword="null"/> when a part of it has no value.</returns>
    public EntityKey? FindKey(object entity)
    {
        object?[] row = Read(entity);
        foreach (EntityLink link in Links.Where(link => link.IsOnSource && link.Index >= 0 && Key.Contains(link.SourceSlots[0])))
        {
            if (Accessor.GetNavigation(entity, link.Index) is { } other)
            {
                row[link.SourceSlots[0]] = link.Target.GetMap(other).FindKey(other)?.Reference;
            }
        }

        return EntityKey.Create(row, Key);
    }

    /// <summary>
    /// Reads the key of an entity.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The stored key.</returns>
    /// <exception cref="InvalidOperationException">A part of the key has no value.</exception>
    public EntityKey GetKey(object entity) => FindKey(entity) ?? throw new InvalidOperationException(
        string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyMissing, Accessor.Type.Name));

    /// <summary>
    /// Converts a key to what the database compares.
    /// </summary>
    /// <param name="key">The stored key.</param>
    /// <returns>The values that the client sends for it.</returns>
    public partial IReadOnlyList<object?> GetSentKey(EntityKey key);

    /// <summary>
    /// Takes a key of this class from the value of a foreign key.
    /// </summary>
    /// <param name="reference">The value, which can itself be a key with several parts when it is the only part here.</param>
    /// <returns>The key that it leads to.</returns>
    public EntityKey ReadReference(object reference) => Key.Count > 1 ? (EntityKey)reference : new EntityKey(reference);

    /// <summary>
    /// Gets the map for an object, which can have a derived class.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The map of its class.</returns>
    /// <exception cref="InvalidOperationException">The class is not stored with this one, so its other values would be lost.</exception>
    public EntityMap GetMap(object entity) => Family.FirstOrDefault(map => map.Accessor.Type == entity.GetType())
        ?? throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityClassDiffers,
            entity.GetType().Name, Accessor.Type.Name));

    /// <summary>
    /// Gives an entity the value that tells its class, when a property has it.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <param name="row">The stored values of the entity.</param>
    partial void SetKind(object entity, object?[] row);

    /// <summary>
    /// Lets the maps of a model lead to each other.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="maps">The maps by their class.</param>
    private static void Connect(IOrmModel model, IReadOnlyDictionary<Type, EntityMap> maps)
    {
        ILookup<IOrmEntityType, EntityMap> families = maps.Values.SelectMany(map => GetBases(map.Entity).Select(type => (Type: type, Map: map)))
            .ToLookup(member => member.Type, member => member.Map);
        foreach (EntityMap map in maps.Values)
        {
            map.Root = maps[GetBases(map.Entity).Last().Type];
            map.Family = [.. families[map.Entity]];
            map.Links = [.. map.Entity.Navigations.Select((navigation, index)
                => new EntityLink(navigation, index, map, maps[navigation.Target.Type], model.Relationships.Contains(navigation)))];
        }

        static IEnumerable<IOrmEntityType> GetBases(IOrmEntityType entity)
        {
            for (IOrmEntityType? type = entity; type is not null; type = type.BaseType)
            {
                yield return type;
            }
        }
    }
}
