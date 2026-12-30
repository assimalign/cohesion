using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Database.KeyValuePair.Orm;
using Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityMap
{
    private const char separator = '/';

    /// <summary>
    /// Gets how the key of an entry is written, such as <c>carts/{id}/items/{sku}</c>.
    /// </summary>
    public required string Entry { get; init; }

    /// <summary>
    /// Gets the name of the entries, which follows the key of the parent if there is one.
    /// </summary>
    public required string Segment { get; init; }

    public partial string Place => Entry;

    /// <summary>
    /// Gets the relationship to the entity that this one is stored under.
    /// </summary>
    public EntityLink? Parent { get; private set; }

    /// <summary>
    /// Gets the relationships to the entities that are stored under this one, at every depth.
    /// </summary>
    public IReadOnlyList<EntityLink> Children { get; private set; } = [];

    /// <summary>
    /// Creates the maps for the entities of a model.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="accessors">The access to the objects of each class.</param>
    /// <returns>The maps by their class.</returns>
    /// <exception cref="InvalidOperationException">An entry cannot have a value.</exception>
    public static IReadOnlyDictionary<Type, EntityMap> Create(KeyValueOrmModel model, IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        Dictionary<Type, EntityMap> maps = model.Entities.ToDictionary(entity => entity.Type, entity => Create(entity, accessors[entity.Type]));
        Connect(model, maps);
        foreach (EntityMap map in maps.Values)
        {
            map.Parent = map.Links.FirstOrDefault(link => link.IsOnSource);
            map.Children = [.. GetChildren(map)];
        }

        return maps;

        static IEnumerable<EntityLink> GetChildren(EntityMap map)
            => map.Links.Where(link => !link.IsOnSource).SelectMany(link => GetChildren(link.Target).Prepend(link));
    }

    /// <summary>
    /// Writes a key as the one of its entry, such as <c>carts/7/items/A</c>.
    /// </summary>
    /// <param name="key">The stored key.</param>
    /// <returns>The key of the entry.</returns>
    public string WriteKey(EntityKey key)
    {
        IEnumerable<string> parts = Key.Zip(key.Parts).Where(part => part.First != Parent?.SourceSlots[0]).Select(part => WritePart(part.First, part.Second));
        string start = Parent is null ? Segment : $"{Parent.Target.WriteKey(GetParentKey(key))}{separator}{Segment}";
        return string.Join(separator, parts.Prepend(start));
    }

    /// <summary>
    /// Takes the key of the parent from the key of an entity.
    /// </summary>
    /// <param name="key">The stored key.</param>
    /// <returns>The key of the parent.</returns>
    public EntityKey GetParentKey(EntityKey key)
        => Parent!.Target.ReadReference(Key.Zip(key.Parts).First(part => part.First == Parent.SourceSlots[0]).Second);

    /// <summary>
    /// Finds the parent for the key of an entry.
    /// </summary>
    /// <param name="text">The key of the entry.</param>
    /// <param name="parts">The parts that follow the segment of this class, as they are written.</param>
    /// <returns>The key of the parent's entry, or <see langword="null"/> when the key is not one of this class.</returns>
    public string? FindParent(string text, out string[] parts)
    {
        // No part has a separator in it, but the segment can have one.
        string[] all = text.Split(separator);
        parts = all.Length >= Key.Count ? all[^(Key.Count - 1)..] : [];
        string start = text[..^parts.Sum(part => part.Length + 1)];
        string segment = $"{separator}{Segment}";
        return parts.Length == Key.Count - 1 && start.EndsWith(segment, StringComparison.Ordinal) ? start[..^segment.Length] : null;
    }

    /// <summary>
    /// Reads the key of an entity from the parts that <see cref="FindParent"/> found.
    /// </summary>
    /// <param name="parent">The key of the parent.</param>
    /// <param name="parts">The parts as they are written.</param>
    /// <returns>The stored key.</returns>
    /// <exception cref="InvalidOperationException">
    /// A part is not written as this class writes it, such as <c>07</c> for a number. Two entries could be one entity otherwise.
    /// </exception>
    public EntityKey ReadKey(EntityKey parent, string[] parts)
    {
        Queue<string> rest = new(parts);
        return new EntityKey([.. Key.Select(slot => slot == Parent!.SourceSlots[0] ? parent.Reference : ReadPart(slot, rest.Dequeue()))]);
    }

    /// <summary>
    /// Reads the stored values of an entity from its entry.
    /// </summary>
    /// <param name="key">The stored key.</param>
    /// <param name="stored">The entry.</param>
    /// <returns>The values in the order of <see cref="Slots"/>.</returns>
    /// <exception cref="InvalidOperationException">The entry has a value that its property cannot have.</exception>
    public object?[] Read(EntityKey key, KeyValueClientEntry stored)
    {
        JsonElement value = ReadObject(stored);
        object?[] row = [.. Slots.Select((slot, i) => Key.Contains(i) ? null : slot.Read(value))];
        foreach ((int slot, object part) in Key.Zip(key.Parts))
        {
            row[slot] = part;
        }

        return row;
    }

    /// <summary>
    /// Reads the value of an entry as it is.
    /// </summary>
    /// <param name="stored">The entry.</param>
    /// <returns>The JSON object.</returns>
    /// <exception cref="InvalidOperationException">The value is no JSON object.</exception>
    public JsonElement ReadObject(KeyValueClientEntry stored)
    {
        JsonException? error = null;
        try
        {
            if (JsonElement.Parse(stored.Value.Span) is { ValueKind: JsonValueKind.Object } value)
            {
                return value;
            }
        }
        catch (JsonException invalid)
        {
            error = invalid;
        }

        throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntryNotObject, Accessor.Type.Name, Place), error);
    }

    public override string ToString() => $"{Accessor.Type.Name} in {Place}";

    private static EntityMap Create(KeyValueOrmEntity entity, EntityAccessor accessor)
    {
        Type type = entity.Type;
        // The values of the class come first, in the order of its members.
        List<EntitySlot> slots = [.. entity.Entry.Properties.Select((property, i) =>
        {
            OrmEntityMember member = accessor.Values[i];
            StoredType stored = StoredType.Find(member.StoredType!) ?? throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.TypeNotStored, type.Name, member.Path, member.StoredType!.Name));
            return new EntitySlot(type, property.Member.Name, ValueMapping.Create(member, stored), property.Member.IsRequired)
            {
                Entry = entity.Entry.KeyPattern,
                Property = property.Name,
                Reference = property.Navigation
            };
        })];
        if (entity.Navigations.FirstOrDefault(navigation => navigation.IsOnDependent) is { } parent && slots.All(slot => slot.Reference is null))
        {
            // The map of the parent reads and writes this part of the key.
            StoredType text = StoredType.Find(typeof(string))!;
            slots.Add(new EntitySlot(type, parent.Name, new ValueMapping(text.Type, text), IsRequired: true) { Entry = entity.Entry.KeyPattern, Reference = parent });
        }

        return new EntityMap(entity, accessor, slots.AsReadOnly()) { Entry = entity.Entry.KeyPattern, Segment = entity.Segment };
    }

    // A slash separates the parts, so one inside a part has to look different, as in a JSON Pointer (RFC 6901).
    private string WritePart(int slot, object part) => Slots[slot].Mapping.Stored.ToText(part).Replace("~", "~0").Replace("/", "~1");

    private object ReadPart(int slot, string text)
        => Slots[slot].Mapping.Stored.TryReadText(text.Replace("~1", "/").Replace("~0", "~"), out object? part) && WritePart(slot, part!) == text ? part!
            : throw Slots[slot].CreateInvalid(text);
}
