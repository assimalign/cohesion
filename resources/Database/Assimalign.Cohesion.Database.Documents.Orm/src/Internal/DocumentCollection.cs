using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm.Internal;

internal sealed class DocumentCollection
{
    public DocumentCollection(IOrmEntityType entity, string name, IReadOnlyList<DocumentField> fields)
    {
        Entity = entity;
        Name = name;
        Fields = fields;
        Key = [.. entity.Key.Select(part => fields.First(field => field.Member == part || field.Reference == part))];
        Discriminator = fields.FirstOrDefault(field => field.DiscriminatorValue is not null);
    }

    public IOrmEntityType Entity { get; }

    public string Name { get; }

    public IReadOnlyList<DocumentField> Fields { get; }

    public IReadOnlyList<DocumentField> Key { get; }

    public DocumentField? Discriminator { get; }

    /// <summary>
    /// Checks that the documents of every concrete class can be told apart from the others in one collection.
    /// </summary>
    /// <param name="shared">The entities stored under one name, in declaration order.</param>
    /// <param name="entities">Every entity of the model, in declaration order.</param>
    /// <exception cref="InvalidOperationException">
    /// A class given a name of its own occupies the collection of a base class, or the concrete classes lack distinct
    /// values of the same type under one name.
    /// </exception>
    public static void EnsureDistinct(IReadOnlyList<DocumentCollection> shared, IReadOnlyList<IOrmEntityType> entities)
    {
        string place = shared[0].Name;
        foreach (IOrmEntityType entity in shared.Select(collection => collection.Entity).Where(entity => entity.BaseType is null))
        {
            if (shared.Any(other => entity.Type.IsSubclassOf(other.Entity.Type)))
            {
                // Without a name it would be stored with its nearest base. Base classes come first, so that is the last one.
                IOrmEntityType parent = entities.Last(other => entity.Type.IsSubclassOf(other.Type));
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DerivedNameRepeated,
                    entity.Type.Name, place, parent.Type.Name));
            }
        }

        DocumentCollection[] concrete = [.. shared.Where(collection => !collection.Entity.Type.IsAbstract)];
        if (concrete.Length < 2)
        {
            return;
        }

        var first = concrete[0];
        if (concrete.FirstOrDefault(collection => collection.Discriminator is null) is { } missing)
        {
            var other = missing == first ? concrete[1] : first;
            var later = missing == first ? other : missing;
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorMissing,
                missing.Entity.Type.Name, other.Entity.Type.Name, place, missing.Entity.Name, later.Entity.Type.Name));
        }

        (_, string name, _, object? value) = first.Discriminator!;
        Dictionary<object, DocumentCollection> values = [];
        foreach (var collection in concrete)
        {
            (_, string otherName, _, object? otherValue) = collection.Discriminator!;
            if (otherName != name)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorNameDiffers,
                    first.Entity.Type.Name, collection.Entity.Type.Name, place, name, otherName));
            }

            if (otherValue!.GetType() != value!.GetType())
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorTypeDiffers,
                    first.Entity.Type.Name, collection.Entity.Type.Name, place, value.GetType().Name, otherValue.GetType().Name));
            }

            if (!values.TryAdd(otherValue, collection))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorValueRepeated,
                    values[otherValue].Entity.Type.Name, collection.Entity.Type.Name, place, otherValue));
            }
        }
    }

    public override string ToString()
        => $"{Name} {{ {string.Join(", ", Fields)} }} key ({string.Join(", ", Key.Select(field => field.Name))})";
}
