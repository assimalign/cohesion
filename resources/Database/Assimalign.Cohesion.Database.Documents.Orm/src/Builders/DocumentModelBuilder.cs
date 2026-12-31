using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Declares document collections and reference fields.
/// </summary>
/// <remarks>
/// By default a collection is the regular plural of its class name without the <c>Entity</c> suffix and a field
/// is its property, both in camel case. A name that ends in a single <c>s</c> is taken as a plural and stays as
/// it is. A value object is a nested object. A reference is a field with the related key (<c>userId</c>), and a
/// many-to-many relationship an array of keys in the declaring document.
/// </remarks>
public sealed class DocumentModelBuilder : OrmModelBuilder
{
    private readonly Dictionary<Type, EntityAccessor> _accessors = [];
    private readonly Dictionary<Type, (string Name, object Value)> _discriminators = [];

    /// <summary>
    /// Initializes a builder for document collections and reference fields.
    /// </summary>
    public DocumentModelBuilder()
        : base(storesDerivedWithBase: true)
    {
    }

    /// <summary>
    /// Stores the entity in the same place as its base class when the base is declared too,
    /// or else in a place named after the class.
    /// </summary>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="configure">Optional declarations for the key, discriminator, values and relationships.</param>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, an inherited property is missing or has a different type, or the model is built.</exception>
    public void Collection<TEntity>(Action<DocumentCollectionBuilder<TEntity>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
        => AddCollection(name: null, configure);

    /// <summary>
    /// Declares an entity with the selected collection name.
    /// </summary>
    /// <remarks>
    /// A class with a name of its own is stored apart from its base and declares its own key and relationships.
    /// Leave the name out or repeat the name given to the base to store both in one place.
    /// Several classes can share a name. Each concrete class then needs
    /// <see cref="DocumentCollectionBuilder{TEntity}.HasDiscriminator"/>.
    /// </remarks>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="name">The collection name in the database.</param>
    /// <param name="configure">Optional declarations for the key, discriminator, values and relationships.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, an inherited property is missing or has a different type, or the model is built.</exception>
    public void Collection<TEntity>(string name, Action<DocumentCollectionBuilder<TEntity>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        AddCollection(name, configure);
    }

    /// <summary>
    /// Builds the database layout from the validated entity declarations.
    /// </summary>
    /// <param name="model">The validated model of classes and relationships.</param>
    /// <returns>The model with document collections and reference fields.</returns>
    /// <exception cref="InvalidOperationException">A field name conflicts with a value, a reference or a nested object,
    /// the key names a field twice, a discriminator is invalid, the collection cannot distinguish its entities, or a
    /// property has a type that a document cannot have.</exception>
    protected override IOrmModel CreateModel(IOrmModel model)
    {
        DocumentOrmModel built = new(model);
        List<DocumentOrmCollection> collections = [];
        foreach (DocumentOrmEntity entity in built.Entities)
        {
            AddToCollection(entity, collections);
            EnsureUniqueNames(entity, entity.Values, StoredName, StringComparer.Ordinal);
            List<DocumentOrmField> fields = [.. entity.Values.Select(member => new DocumentOrmField(StoredName(member), member))];
            entity.Fields = fields.AsReadOnly();
            AddDiscriminator(entity, fields);
            AddReferences(built, entity, fields);
            HashSet<string> key = new(StringComparer.Ordinal);
            if (entity.KeyFields.FirstOrDefault(field => !key.Add(field.Name)) is { } repeated)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyFieldRepeated, entity.Type.Name, repeated.Name));
            }
        }

        foreach (DocumentOrmCollection collection in collections)
        {
            EnsureDistinct(collection, built.Entities);
            collection.Fields = [.. collection.Entities.SelectMany(entity => entity.Fields).DistinctBy(field => (field.Name, field.Member))];
        }

        built.Collections = collections.AsReadOnly();
        built.Maps = EntityMap.Create(built, _accessors);
        return built;
    }

    internal void SetDiscriminator(IOrmEntity entity, string name, object value)
    {
        EnsureNotBuilt();
        _discriminators[entity.Type] = (name, value);
    }

    private static string Describe(IOrmEntityNavigation navigation) => $"{navigation.Source.Type.Name}.{navigation.Name}";

    private static string ToCamelCase(string path) => string.Join('.', path.Split('.').Select(JsonNamingPolicy.CamelCase.ConvertName));

    private string StoredName(IOrmEntityMember value) => GetName(value) ?? ToCamelCase(value.Name);

    private void AddToCollection(DocumentOrmEntity entity, List<DocumentOrmCollection> collections)
    {
        string name = GetName(entity.Declaration, type => PluralName.Get(ToCamelCase(type)));
        DocumentOrmCollection? collection = collections.Find(collection => collection.Name == name);
        if (collection is null)
        {
            collection = new DocumentOrmCollection(name);
            collections.Add(collection);
        }

        collection.Add(entity);
        entity.Collection = collection;
    }

    // Finds the property that holds the key of a related document, or adds a field of its own beside the properties.
    private void AddReferences(DocumentOrmModel model, DocumentOrmEntity entity, List<DocumentOrmField> fields)
    {
        Dictionary<string, DocumentOrmNavigation> references = new(StringComparer.Ordinal);
        foreach (DocumentOrmNavigation relationship in model.Relationships)
        {
            // Only the declaring document holds the array of keys in a many-to-many relationship.
            DocumentOrmNavigation reference = relationship.Inverse.IsOnDependent ? relationship.Inverse : relationship;
            if (!entity.Navigations.Contains(reference))
            {
                continue;
            }

            IOrmEntityMember? property = ReferenceValue.Find(reference.Declaration, GetName, StoredName, StringComparer.Ordinal);
            string name = property is null
                ? GetName(reference.Declaration) ?? ToCamelCase(reference.Name) + (reference.IsCollection ? "" : "Id")
                : StoredName(property);
            if (!references.TryAdd(name, relationship))
            {
                throw RepeatedField(Describe(references[name]));
            }

            DocumentOrmField? field = fields.Find(existing => existing.Name == name);
            if (field is null)
            {
                field = new DocumentOrmField(name, reference);
                fields.Add(field);
            }
            else if (field.Member is not { } value)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorIsReference,
                    name, entity.Collection.Name, Describe(relationship)));
            }
            else if (!ReferenceValue.CanHold(reference, value, out var mismatch))
            {
                string member = $"{entity.Type.Name}.{value.Name}";
                if (mismatch is { } types)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ReferenceTypeDiffers,
                        member, Describe(relationship), types.Value.Name, reference.Target.Type.Name, types.Key.Name));
                }

                throw RepeatedField(member);
            }

            field.Navigation = reference;
            if (reference.Source == entity)
            {
                reference.Field = field;
                reference.Inverse.Field = field;
            }

            InvalidOperationException RepeatedField(string other) => new(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ReferenceFieldRepeated, other, Describe(relationship), name, entity.Collection.Name));
        }

        foreach (DocumentOrmField field in fields)
        {
            if (fields.Any(other => other.Name.StartsWith(field.Name + ".", StringComparison.Ordinal)))
            {
                string member = field.Member is IOrmEntityNavigation
                    ? Describe(references[field.Name])
                    : $"{entity.Type.Name}.{field.Member?.Name ?? field.Name}";
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.FieldIsObject,
                    member, field.Name, entity.Type.Name));
            }
        }
    }

    // Marks the property that holds the discriminator, or adds a field of its own beside the properties.
    private void AddDiscriminator(DocumentOrmEntity entity, List<DocumentOrmField> fields)
    {
        if (!_discriminators.TryGetValue(entity.Type, out var discriminator))
        {
            return;
        }

        entity.DiscriminatorValue = discriminator.Value;
        DocumentOrmEntity root = entity;
        while (root.BaseEntity is { } parent)
        {
            root = parent;
        }

        // Objects of every class stored together are told apart by the same field, so the topmost class has to have it.
        if (FindProperty(root) is not { } property)
        {
            if (FindProperty(entity) is { } derived)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorOnDerived,
                    entity.Type.Name, derived.Name, root.Type.Name));
            }

            if (fields.Find(field => field.Name == discriminator.Name) is { Member: { } other })
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorNameTaken,
                    entity.Type.Name, other.Name, discriminator.Name));
            }

            entity.Discriminator = new DocumentOrmField(discriminator.Name, member: null);
            fields.Add(entity.Discriminator);
            return;
        }

        if (root.Key is [var key] && key == property)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorIsKey, root.Type.Name, property.Name));
        }

        Type stored = property.StoredType!;
        if (discriminator.Value.GetType() != stored)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorMemberDiffers,
                entity.Type.Name, property.Name, stored.Name, discriminator.Value, discriminator.Value.GetType().Name));
        }

        entity.Discriminator = fields.Find(field => field.Member == property);

        IOrmEntityMember? FindProperty(DocumentOrmEntity owner)
        {
            var direct = owner.Values.Where(value => !value.Name.Contains('.'));
            return direct.FirstOrDefault(value => discriminator.Name.Equals(value.Name, StringComparison.OrdinalIgnoreCase))
                ?? direct.FirstOrDefault(value => discriminator.Name.Equals(GetName(value), StringComparison.OrdinalIgnoreCase));
        }
    }

    // Checks that the documents of every concrete class can be told apart from the others in one collection.
    private static void EnsureDistinct(DocumentOrmCollection collection, IReadOnlyList<DocumentOrmEntity> entities)
    {
        string place = collection.Name;
        foreach (DocumentOrmEntity entity in collection.Entities.Where(entity => entity.BaseEntity is null))
        {
            if (collection.Entities.Any(other => entity.Type.IsSubclassOf(other.Type)))
            {
                // Without a name it would be stored with its nearest base. Base classes come first, so that is the last one.
                DocumentOrmEntity parent = entities.Last(other => entity.Type.IsSubclassOf(other.Type));
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DerivedNameRepeated,
                    entity.Type.Name, place, parent.Type.Name));
            }
        }

        DocumentOrmEntity[] concrete = [.. collection.Entities.Where(entity => !entity.Type.IsAbstract)];
        if (concrete.Length < 2)
        {
            return;
        }

        DocumentOrmEntity first = concrete[0];
        if (concrete.FirstOrDefault(entity => entity.Discriminator is null) is { } missing)
        {
            DocumentOrmEntity other = missing == first ? concrete[1] : first;
            DocumentOrmEntity later = missing == first ? other : missing;
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorMissing,
                missing.Type.Name, other.Type.Name, place, missing.Name, later.Type.Name));
        }

        string name = first.Discriminator!.Name;
        Type type = first.DiscriminatorValue!.GetType();
        Dictionary<object, DocumentOrmEntity> values = [];
        foreach (DocumentOrmEntity entity in concrete)
        {
            object value = entity.DiscriminatorValue!;
            if (entity.Discriminator!.Name != name)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorNameDiffers,
                    first.Type.Name, entity.Type.Name, place, name, entity.Discriminator.Name));
            }

            if (value.GetType() != type)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorTypeDiffers,
                    first.Type.Name, entity.Type.Name, place, type.Name, value.GetType().Name));
            }

            if (!values.TryAdd(value, entity))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorValueRepeated,
                    values[value].Type.Name, entity.Type.Name, place, value));
            }
        }
    }

    private void AddCollection<TEntity>(string? name, Action<DocumentCollectionBuilder<TEntity>>? configure)
        where TEntity : class, IOrmEntity<TEntity>
    {
        DocumentCollectionBuilder<TEntity> collection = new(this, name);
        _accessors.Add(typeof(TEntity), new EntityAccessor<TEntity>());
        configure?.Invoke(collection);
    }
}
