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
    /// <summary>
    /// Initializes a builder for document collections and reference fields.
    /// </summary>
    public DocumentModelBuilder()
    {
    }

    /// <summary>
    /// Stores the entity in the same place as its base class when the base is declared too,
    /// or else in a place named after the class.
    /// </summary>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="configure">Optional declarations for the key, discriminator, values and relationships.</param>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, an inherited property is missing or has a different type, or the model is built.</exception>
    public void Collection<TEntity>(Action<OrmEntityBuilder<TEntity, DocumentReferenceBuilder>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
        => AddCollection(name: null, configure);

    /// <summary>
    /// Declares an entity with the selected collection name.
    /// </summary>
    /// <remarks>
    /// A class with a name of its own is stored apart from its base and declares its own key and relationships.
    /// Leave the name out or repeat the name given to the base to store both in one place.
    /// Several classes can share a name. Each concrete class then needs <c>HasDiscriminator</c>.
    /// </remarks>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="name">The collection name in the database.</param>
    /// <param name="configure">Optional declarations for the key, discriminator, values and relationships.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, an inherited property is missing or has a different type, or the model is built.</exception>
    public void Collection<TEntity>(string name, Action<OrmEntityBuilder<TEntity, DocumentReferenceBuilder>>? configure = null)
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
    /// the key names a field twice, or the collection cannot distinguish its entities.</exception>
    protected override IOrmModel CreateModel(IOrmModel model)
    {
        string StoredName(IOrmTypeMember value) => GetName(value) ?? ToCamelCase(value.Name);

        List<DocumentCollection> collections = [];
        foreach (IOrmEntityType entity in model.Entities)
        {
            string name = GetName(entity, type => PluralName.Get(ToCamelCase(type)));
            IOrmTypeMember? discriminator = GetDiscriminator(entity, out object? value);
            var members = discriminator is null ? entity.Values : entity.Values.Union([discriminator]);
            EnsureUniqueNames(entity, members, StoredName, StringComparer.Ordinal);
            List<DocumentField> fields = [.. members.Select(member => new DocumentField(member, StoredName(member),
                DiscriminatorValue: member == discriminator ? value : null))];

            // Only the declaring document holds the array of keys in a many-to-many relationship.
            Dictionary<string, IOrmEntityNavigation> references = new(StringComparer.Ordinal);
            foreach (IOrmEntityNavigation relationship in model.Relationships)
            {
                IOrmEntityNavigation reference = relationship.Inverse.IsOnDependent ? relationship.Inverse : relationship;
                if (!entity.Navigations.Contains(reference))
                {
                    continue;
                }

                IOrmTypeMember? property = ReferenceValue.Find(reference, GetName, StoredName, StringComparer.Ordinal);
                string field = property is null
                    ? GetName(reference) ?? ToCamelCase(reference.Name) + (reference.IsCollection ? "" : "Id")
                    : StoredName(property);
                if (!references.TryAdd(field, relationship))
                {
                    throw RepeatedField(Describe(references[field]));
                }

                int index = fields.FindIndex(existing => existing.Name == field);
                if (index < 0)
                {
                    fields.Add(new DocumentField(reference, field, reference));
                }
                else if (!entity.Values.Contains(fields[index].Member))
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorIsReference,
                        field, name, Describe(relationship)));
                }
                else if (ReferenceValue.CanHold(reference, fields[index].Member, out var mismatch))
                {
                    fields[index] = fields[index] with { Reference = reference };
                }
                else
                {
                    string member = $"{entity.Type.Name}.{fields[index].Member.Name}";
                    if (mismatch is { } types)
                    {
                        throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ReferenceTypeDiffers,
                            member, Describe(relationship), types.Value.Name, reference.Target.Type.Name, types.Key.Name));
                    }

                    throw RepeatedField(member);
                }

                InvalidOperationException RepeatedField(string other) => new(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ReferenceFieldRepeated, other, Describe(relationship), field, name));
            }

            foreach (DocumentField field in fields)
            {
                if (fields.Any(other => other.Name.StartsWith(field.Name + ".", StringComparison.Ordinal)))
                {
                    string member = field.Member is IOrmEntityNavigation
                        ? Describe(references[field.Name])
                        : $"{entity.Type.Name}.{field.Member.Name}";
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.FieldIsObject,
                        member, field.Name, entity.Type.Name));
                }
            }

            DocumentCollection collection = new(entity, name, fields.AsReadOnly());
            HashSet<string> key = new(StringComparer.Ordinal);
            if (collection.Key.FirstOrDefault(field => !key.Add(field.Name)) is { } repeated)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyFieldRepeated, entity.Type.Name, repeated.Name));
            }

            collections.Add(collection);
        }

        foreach (var place in collections.GroupBy(collection => collection.Name))
        {
            EnsureDiscriminators(place.Key, place.Select(collection => collection.Entity), StoredName, StringComparer.Ordinal);
        }

        return new DocumentModel(model, collections.AsReadOnly());
    }

    private static string Describe(IOrmEntityNavigation navigation) => $"{navigation.Source.Type.Name}.{navigation.Name}";

    private static string ToCamelCase(string path) => string.Join('.', path.Split('.').Select(JsonNamingPolicy.CamelCase.ConvertName));

    private void AddCollection<TEntity>(string? name, Action<OrmEntityBuilder<TEntity, DocumentReferenceBuilder>>? configure)
        where TEntity : class, IOrmEntity<TEntity>
    {
        OrmEntityBuilder<TEntity, DocumentReferenceBuilder> collection = new(this, name, (navigation, setName) => new DocumentReferenceBuilder(navigation, setName));
        configure?.Invoke(collection);
    }
}
