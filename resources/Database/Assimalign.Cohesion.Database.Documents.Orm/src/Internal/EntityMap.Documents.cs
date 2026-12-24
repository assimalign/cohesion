using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityMap
{
    public required DocumentCollection Collection { get; init; }

    /// <summary>
    /// Gets how the key becomes the id of a document.
    /// </summary>
    public required DocumentKey Id { get; init; }

    /// <summary>
    /// Gets the value that tells the class of a document, or <see langword="null"/> when nothing has to.
    /// </summary>
    public (EntitySlot Slot, object Value)? Kind { get; init; }

    public partial string Place => Collection.Name;

    /// <summary>
    /// Creates the maps for the entities of a model.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="collections">Its collections.</param>
    /// <param name="accessors">The access to the objects of each class.</param>
    /// <returns>The maps by their class.</returns>
    /// <exception cref="InvalidOperationException">A document cannot have a value.</exception>
    public static IReadOnlyDictionary<Type, EntityMap> Create(IOrmModel model, IReadOnlyList<DocumentCollection> collections,
        IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        Dictionary<Type, EntityMap> maps = collections.ToDictionary(collection => collection.Entity.Type, collection => Create(collection, accessors));
        Connect(model, maps);
        foreach (EntityLink link in maps.Values.SelectMany(map => map.Links).Where(link => link.IsPair))
        {
            EntityMap owner = link.IsDeclared ? link.Source : link.Target;
            IOrmEntityNavigation declared = link.IsDeclared ? link.Navigation : link.Navigation.Inverse;
            link.SetField(owner.Collection.Fields.First(field => field.Reference == declared).Name);
        }

        return maps;
    }

    public partial IReadOnlyList<object?> GetSentKey(EntityKey key) => [Id.Write(key)];

    /// <summary>
    /// Forms the condition that a document has this class or a derived one.
    /// </summary>
    /// <param name="statement">The statement for the parameter.</param>
    /// <param name="name">The name of the document in the statement.</param>
    /// <returns>The condition, or <see langword="null"/> when every document of the collection has.</returns>
    public string? GetKind(QueryStatement statement, string name)
    {
        (EntitySlot Slot, object Value)[] kinds = [.. Family.Select(map => map.Kind).OfType<(EntitySlot, object)>()];
        object?[] values = [.. kinds.Select(kind => kind.Slot.Mapping.ToSent(kind.Value))];
        return values.Length == 0 ? null
            : $"{name}{kinds[0].Slot.Access} {(values is [var only] ? $"= {statement.AddParameter(only)}" : $"IN {statement.AddParameter(values)}")}";
    }

    /// <summary>
    /// Finds the class of a document.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>The map for this class or a derived one, or <see langword="null"/> for a document of another class.</returns>
    public EntityMap? FindClass(JsonElement document) => document.ValueKind != JsonValueKind.Object ? null
        : Family.FirstOrDefault(map => !map.Accessor.Type.IsAbstract && (map.Kind is not { } kind || kind.Value.Equals(kind.Slot.Read(document))));

    /// <summary>
    /// Reads the stored values of an entity from its document.
    /// </summary>
    /// <param name="id">The id of the document.</param>
    /// <param name="document">The document.</param>
    /// <returns>The values in the order of <see cref="Slots"/>.</returns>
    /// <exception cref="InvalidOperationException">The document has a value that its property cannot have.</exception>
    public object?[] Read(string id, JsonElement document)
    {
        EntityKey key = Id.Read(id) ?? throw Slots[Key[0]].CreateInvalid(id);
        object?[] row = [.. Slots.Select((slot, i) => Key.Contains(i) ? null : slot.Read(document))];
        foreach ((int slot, object part) in Key.Zip(key.Parts))
        {
            row[slot] = part;
        }

        return row;
    }

    public override string ToString() => $"{Accessor.Type.Name} in {Collection.Name}";

    // A new entity does not have it yet, and what is stored depends on the class alone.
    partial void SetKind(object entity, object?[] row)
    {
        if (Kind is { } kind && Slots.Index().FirstOrDefault(slot => slot.Item == kind.Slot) is { Item: not null, Index: var index }
            && !kind.Value.Equals(row[index]))
        {
            row[index] = kind.Value;
            Accessor.SetValue(entity, index, kind.Value);
        }
    }

    private static EntityMap Create(DocumentCollection collection, IReadOnlyDictionary<Type, EntityAccessor> accessors)
    {
        IOrmEntityType entity = collection.Entity;
        EntityAccessor accessor = accessors[entity.Type];
        // The values of the class come first, in the order of its members.
        List<EntitySlot> slots = [.. entity.Values.Select((value, i) =>
        {
            DocumentField field = collection.Fields.First(field => field.Member == value);
            OrmEntityMember member = accessor.Values[i];
            StoredType stored = (field.Reference is null ? StoredType.Find(member.StoredType!)
                : StoredType.FindReference(GetKey(field.Reference.Target), member.StoredType)) ?? throw NotStored(entity, member);
            return CreateSlot(field, value.Name, ValueMapping.Create(member, stored), value.IsRequired);
        })];
        slots.AddRange(collection.Fields.Where(field => field.Member is IOrmEntityNavigation { IsCollection: false }).Select(field =>
        {
            StoredType stored = StoredType.FindReference(GetKey(field.Reference!.Target));
            return CreateSlot(field, field.Reference.Name, new ValueMapping(stored.Type, stored), entity.Key.Contains(field.Reference));
        }));

        (EntitySlot, object)? kind = null;
        if (collection.Discriminator is { DiscriminatorValue: { } value } discriminator)
        {
            ValueMapping mapping = ValueMapping.Find(value.GetType())!;
            kind = (slots.Find(slot => slot.Field == discriminator.Name) ?? CreateSlot(discriminator, discriminator.Name, mapping, isRequired: true), value);
        }

        return new EntityMap(entity, accessor, slots.AsReadOnly()) { Collection = collection, Id = GetKey(entity), Kind = kind };

        EntitySlot CreateSlot(DocumentField field, string path, ValueMapping mapping, bool isRequired)
            => new(entity.Type, path, mapping, isRequired) { Collection = collection.Name, Field = field.Name, Reference = field.Reference };

        DocumentKey GetKey(IOrmEntityType type) => new([.. type.Key.Select(part =>
        {
            if (part is IOrmEntityNavigation reference)
            {
                return StoredType.FindReference(GetKey(reference.Target));
            }

            OrmEntityMember member = accessors[type.Type].Values[type.Values.Index().First(value => value.Item == part).Index];
            return StoredType.Find(member.StoredType!) ?? throw NotStored(type, member);
        })]);
    }

    private static InvalidOperationException NotStored(IOrmEntityType entity, OrmEntityMember member) => new(string.Format(CultureInfo.CurrentCulture,
        ErrorMessages.TypeNotStored, entity.Type.Name, member.Path, member.StoredType!.Name));
}
