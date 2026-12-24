using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Orm.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm;

/// <summary>
/// Declares key-value entries and their parent keys.
/// </summary>
/// <remarks>
/// By default an entry is the regular plural of its class name without the <c>Entity</c> suffix, in kebab case.
/// A name that ends in a single <c>s</c> is taken as a plural and stays as it is. A child sits under the key of
/// its parent, after the property that leads to it, as in <c>carts/{id}/items/{sku}</c>. An entry has one parent
/// at most, and a many-to-many relationship is refused.
/// </remarks>
public sealed class KeyValueModelBuilder : OrmModelBuilder
{
    /// <summary>
    /// Initializes a builder for key-value entries and their parent keys.
    /// </summary>
    public KeyValueModelBuilder()
    {
    }

    /// <summary>
    /// Stores the entity in the same place as its base class when the base is declared too,
    /// or else in a place named after the class.
    /// </summary>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="configure">Optional declarations for the key, discriminator, values and relationships.</param>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, an inherited property is missing or has a different type, or the model is built.</exception>
    public void Entry<TEntity>(Action<OrmEntityBuilder<TEntity, KeyValueChildBuilder>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
        => AddEntry(name: null, configure);

    /// <summary>
    /// Declares an entity with the selected entry name.
    /// </summary>
    /// <remarks>
    /// A class with a name of its own is stored apart from its base and declares its own key and relationships.
    /// Leave the name out or repeat the name given to the base to store both in one place.
    /// Several classes can share a name. Each concrete class then needs <c>HasDiscriminator</c>.
    /// </remarks>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="name">The entry name in the database.</param>
    /// <param name="configure">Optional declarations for the key, discriminator, values and relationships.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The entity is already declared, a base class is declared late, an inherited property is missing or has a different type, or the model is built.</exception>
    public void Entry<TEntity>(string name, Action<OrmEntityBuilder<TEntity, KeyValueChildBuilder>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        AddEntry(name, configure);
    }

    /// <summary>
    /// Includes the parent reference in a child's key. A parent alone identifies a child only if explicitly selected.
    /// </summary>
    /// <param name="entity">The entity whose entry is being identified.</param>
    /// <param name="declared">The distinct parts selected by <c>HasKey</c>, or an empty list.</param>
    /// <returns>The declared or conventional key with the parent prepended if missing, or an empty list if no key was found.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">An entry has multiple parents, has a parent its base lacks or is under its own key.</exception>
    protected override IReadOnlyList<IOrmTypeMember> GetKey(IOrmEntityType entity, IReadOnlyList<IOrmTypeMember> declared)
    {
        var key = base.GetKey(entity, declared);
        IOrmEntityNavigation? parent = GetParent(entity);
        if (parent is null)
        {
            return key;
        }

        // Follow navigations because an ancestor's key may still be undecided.
        HashSet<IOrmEntityType> path = [entity];
        for (var reference = parent; reference is not null; reference = GetParent(reference.Target))
        {
            if (!path.Add(reference.Target))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntryUnderItself,
                    reference.Source.Type.Name, reference.Target.Type.Name));
            }
        }

        return key.Count == 0 || key.Contains(parent) ? key : [parent, .. key];
    }

    /// <summary>
    /// Builds the database layout from the validated entity declarations.
    /// </summary>
    /// <param name="model">The validated model of classes and relationships.</param>
    /// <returns>The model with key-value entries and their parent keys.</returns>
    /// <exception cref="InvalidOperationException">
    /// Entries cannot be distinguished at one key prefix, or an entry has an incompatible parent,
    /// multiple parents, a repeated parent key, a many-to-many relationship or duplicate property names.
    /// </exception>
    protected override IOrmModel CreateModel(IOrmModel model)
    {
        if (model.Relationships.FirstOrDefault(end => end.IsCollection && end.Inverse.IsCollection) is { } many)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ManyToManyNotSupported,
                many.Source.Type.Name, many.Target.Type.Name));
        }

        List<KeyValueEntry> entries = [];
        foreach (IOrmEntityType entity in model.Entities)
        {
            // Only now are all parent keys known, including those declared after their children.
            if (GetParent(entity) is { } parent)
            {
                var names = parent.Target.Key.SelectMany(part => parent.IsShadow
                    ? ReferenceValue.EntityNames(parent, part.Name) : ReferenceValue.NavigationNames(parent, part.Name));
                if (entity.Key.FirstOrDefault(part => part != parent && names.Contains(part.Name, StringComparer.OrdinalIgnoreCase)) is { } copy)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ParentKeyRepeated,
                        entity.Type.Name, parent.Target.Type.Name, copy.Name));
                }
            }

            string prefix = GetPrefix(entity);
            IOrmTypeMember? discriminator = GetDiscriminator(entity, out object? value);
            var members = discriminator is null ? entity.Values : entity.Values.Union([discriminator]);
            EnsureUniqueNames(entity, members, StoredName, StringComparer.Ordinal);
            entries.Add(new KeyValueEntry(entity, prefix, GetPath(entity, prefix),
                [.. members.Select(member => new KeyValueProperty(member, StoredName(member), member == discriminator ? value : null))]));
        }

        foreach (var place in entries.GroupBy(entry => entry.GetPlace()))
        {
            EnsureDiscriminators(place.First().Prefix, place.Select(entry => entry.Entity), StoredName, StringComparer.Ordinal);
        }

        return new KeyValueModel(model, entries.AsReadOnly());
    }

    private static IOrmEntityNavigation? GetParent(IOrmEntityType entity)
    {
        return entity.Navigations.Where(end => end.IsOnDependent).ToArray() switch
        {
            [var first, var second, ..] => throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ParentDeclaredTwice, entity.Type.Name, Describe(first), Describe(second))),
            [var parent] when entity.BaseType is { } type && parent.Source == entity =>
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DerivedParent,
                    entity.Type.Name, type.Type.Name, parent.Target.Type.Name)),
            [var parent] => parent,
            _ => null
        };
    }

    private string GetPrefix(IOrmEntityType entity)
    {
        IOrmEntityNavigation? parent = GetParent(entity);
        string segment = (parent is null ? null : GetName(parent)) ?? GetName(entity, name =>
            parent is { Inverse.IsShadow: false } ? ToKebabCase(parent.Inverse.Name) : PluralName.Get(ToKebabCase(name)));
        return parent is null ? segment : $"{GetPath(parent.Target)}/{segment}";
    }

    // The prefix already includes the entire key of the parent.
    private string GetPath(IOrmEntityType entity, string? prefix = null)
        => string.Join('/', entity.Key.Where(part => part is not IOrmEntityNavigation)
            .Select(part => $"{{{StoredName(part)}}}").Prepend(prefix ?? GetPrefix(entity)));

    private static string Describe(IOrmEntityNavigation reference)
        => reference.IsShadow ? $"{reference.Target.Type.Name}.{reference.Inverse.Name}" : reference.Name;

    private string StoredName(IOrmTypeMember value)
        => GetName(value) ?? JsonNamingPolicy.CamelCase.ConvertName(value.Name.Replace(".", "", StringComparison.Ordinal));

    private static string ToKebabCase(string name) => JsonNamingPolicy.KebabCaseLower.ConvertName(name);

    private void AddEntry<TEntity>(string? name, Action<OrmEntityBuilder<TEntity, KeyValueChildBuilder>>? configure)
        where TEntity : class, IOrmEntity<TEntity>
    {
        OrmEntityBuilder<TEntity, KeyValueChildBuilder> entry = new(this, name, (navigation, setName) => new KeyValueChildBuilder(navigation, setName));
        configure?.Invoke(entry);
    }
}
