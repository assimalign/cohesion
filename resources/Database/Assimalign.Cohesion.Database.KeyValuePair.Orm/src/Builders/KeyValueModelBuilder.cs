using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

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
    private readonly Dictionary<Type, EntityAccessor> _accessors = [];

    /// <summary>
    /// Initializes a builder for key-value entries and their parent keys.
    /// </summary>
    public KeyValueModelBuilder()
    {
    }

    /// <summary>
    /// Declares an entity with an entry named after its class.
    /// </summary>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="configure">Optional declarations for the key, values and relationships.</param>
    /// <exception cref="InvalidOperationException">The entity is already declared or the model is built.</exception>
    public void Entry<TEntity>(Action<OrmEntityBuilder<TEntity, KeyValueChildBuilder>>? configure = null)
        where TEntity : class, IOrmEntity<TEntity>
        => AddEntry(name: null, configure);

    /// <summary>
    /// Declares an entity with the selected entry name.
    /// </summary>
    /// <typeparam name="TEntity">The entity class.</typeparam>
    /// <param name="name">The entry name in the database.</param>
    /// <param name="configure">Optional declarations for the key, values and relationships.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The entity is already declared or the model is built.</exception>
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
    /// <exception cref="InvalidOperationException">An entry has multiple parents or is under its own key.</exception>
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
    /// Two entities share a key prefix, or an entry has multiple parents, a repeated parent key,
    /// a many-to-many relationship, duplicate property names or a value that JSON cannot have.
    /// </exception>
    protected override IOrmModel CreateModel(IOrmModel model)
    {
        if (model.Relationships.FirstOrDefault(end => end.IsCollection && end.Inverse.IsCollection) is { } many)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ManyToManyNotSupported,
                many.Source.Type.Name, many.Target.Type.Name));
        }

        KeyValueOrmModel built = new(model);
        Dictionary<KeyValueOrmEntityType, string> prefixes = [];
        foreach (KeyValueOrmEntityType entity in built.Entities)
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

            prefixes.Add(entity, GetPrefix(entity.Declaration));
            EnsureUniqueNames(entity, entity.Values, StoredName, StringComparer.Ordinal);
            IOrmTypeMember? repeated = FindParentKey(entity);
            entity.Segment = GetSegment(entity.Declaration);
            entity.KeyPattern = GetPath(entity.Declaration, prefixes[entity]);
            entity.Properties = [.. entity.Values.Select(member => new KeyValueOrmProperty(StoredName(member), member,
                member == repeated ? (KeyValueOrmNavigation?)GetParent(entity) : null))];
        }

        foreach (var place in prefixes.GroupBy(entry => GetPlace(entry.Value)))
        {
            EnsureOneEntity(place.First().Value, place.Select(entry => entry.Key));
        }

        built.Maps = EntityMap.Create(built, _accessors);
        return built;
    }

    // Placeholder names do not distinguish keys, even when they share a segment with literal text.
    private static string GetPlace(string prefix)
        => string.Join("{}", prefix.Split('{').Select(static (part, index) => index == 0 ? part : part[(part.IndexOf('}') + 1)..]));

    private static IOrmEntityNavigation? GetParent(IOrmEntityType entity)
    {
        return entity.Navigations.Where(end => end.IsOnDependent).ToArray() switch
        {
            [var first, var second, ..] => throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ParentDeclaredTwice, entity.Type.Name, Describe(first), Describe(second))),
            [var parent] => parent,
            _ => null
        };
    }

    // An entity can repeat the key of its parent in a property, such as CartId beside Cart.
    private IOrmTypeMember? FindParentKey(IOrmEntityType entity)
    {
        // HasSegment names the parent's place in the key, and not a property.
        if (GetParent(entity) is not { } parent || ReferenceValue.Find(parent, _ => null, StoredName, StringComparer.Ordinal) is not { } value)
        {
            return null;
        }

        return ReferenceValue.CanHold(parent, value, out var mismatch) ? value : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.ParentKeyTypeDiffers, entity.Type.Name, value.Name, mismatch?.Value.Name, parent.Target.Type.Name, mismatch?.Key.Name));
    }

    private string GetPrefix(IOrmEntityType entity)
        => GetParent(entity) is { } parent ? $"{GetPath(parent.Target)}/{GetSegment(entity)}" : GetSegment(entity);

    private string GetSegment(IOrmEntityType entity)
    {
        IOrmEntityNavigation? parent = GetParent(entity);
        return (parent is null ? null : GetName(parent)) ?? GetName(entity, name =>
            parent is { Inverse.IsShadow: false } ? ToKebabCase(parent.Inverse.Name) : PluralName.Get(ToKebabCase(name)));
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
        _accessors.Add(typeof(TEntity), new EntityAccessor<TEntity>());
        configure?.Invoke(entry);
    }
}
