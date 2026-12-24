using System.Collections;
using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Describes how two entities find each other in one direction of a relationship. Each database adds where it keeps the
/// pairs of a many-to-many relationship.
/// </summary>
internal sealed partial class EntityLink
{
    public EntityLink(IOrmEntityNavigation navigation, int index, EntityMap source, EntityMap target, bool isDeclared)
    {
        Navigation = navigation;
        Index = navigation.IsShadow ? -1 : index;
        Source = source;
        Target = target;
        IsDeclared = isDeclared;
        SourceSlots = navigation.IsOnDependent ? [source.FindForeignKey(navigation)] : source.Key;
        TargetSlots = navigation.Inverse.IsOnDependent ? [target.FindForeignKey(navigation.Inverse)] : target.Key;
    }

    public IOrmEntityNavigation Navigation { get; }

    /// <summary>
    /// Gets the index of the property, or -1 when the source has no property for this direction.
    /// </summary>
    public int Index { get; }

    public EntityMap Source { get; }

    public EntityMap Target { get; }

    /// <summary>
    /// Gets whether the model declares the relationship in this direction.
    /// </summary>
    public bool IsDeclared { get; }

    /// <summary>
    /// Gets the values of the source that lead to the target: its foreign key, or its key.
    /// </summary>
    public IReadOnlyList<int> SourceSlots { get; }

    /// <summary>
    /// Gets the values of the target that lead to the source.
    /// </summary>
    public IReadOnlyList<int> TargetSlots { get; }

    public bool IsCollection => Navigation.IsCollection;

    public bool IsOnSource => Navigation.IsOnDependent;

    /// <summary>
    /// Gets whether the relationship is many-to-many, so that neither entity has a foreign key.
    /// </summary>
    public bool IsPair => !Navigation.IsOnDependent && !Navigation.Inverse.IsOnDependent;

    public EntityLink Inverse => Target.GetLink(Navigation.Inverse);

    /// <summary>
    /// Reads the key that leads to the related entities.
    /// </summary>
    /// <param name="values">The stored values of the source.</param>
    /// <returns>The key of the target when the source has its foreign key, or else the key of the source itself.</returns>
    public EntityKey? GetSourceKey(IReadOnlyList<object?> values) => !IsOnSource ? EntityKey.Create(values, SourceSlots)
        : values[SourceSlots[0]] is { } reference ? EntityKey.FromReference(reference) : null;

    /// <summary>
    /// Reads the related entities of an entity from its property.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The related entities, or <see langword="null"/> for a list that was not loaded.</returns>
    public object[]? GetItems(object entity) => Source.Accessor.GetNavigation(entity, Index) switch
    {
        null => IsCollection ? null : [],
        IEnumerable items when IsCollection => [.. items.OfType<object>()],
        var item => [item]
    };

    /// <summary>
    /// Puts the related entities of an entity into its property.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <param name="items">The related entities.</param>
    public void SetItems(object entity, IReadOnlyList<object> items)
    {
        if (GetItems(entity)?.SequenceEqual(items, ReferenceEqualityComparer.Instance) is true)
        {
            return;
        }

        if (!IsCollection)
        {
            Source.Accessor.SetNavigation(entity, Index, items.FirstOrDefault());
            return;
        }

        // The application can hold on to its list, so the same one changes if it can.
        if (Source.Accessor.GetNavigation(entity, Index) is IList { IsReadOnly: false, IsFixedSize: false } list)
        {
            list.Clear();
        }
        else
        {
            list = Target.Accessor.CreateList();
            Source.Accessor.SetNavigation(entity, Index, list);
        }

        foreach (object item in items)
        {
            list.Add(item);
        }
    }

    public override string ToString() => $"{Source.Accessor.Type.Name}.{Navigation.Name}";
}
