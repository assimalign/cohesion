using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes what the build knows about an entity class. The source generator implements this interface for every
/// class marked with <see cref="OrmEntityAttribute"/>. Applications never implement it by hand.
/// </summary>
/// <remarks>
/// A stored value has the index of its row among the rows of <see cref="Members"/> with a stored type, and exactly
/// that type. A relationship has the index of its name in <see cref="Navigations"/>.
/// </remarks>
/// <typeparam name="TSelf">The marked class.</typeparam>
public interface IOrmEntity<TSelf>
    where TSelf : class, IOrmEntity<TSelf>
{
    /// <summary>
    /// Gets the members in class order. A value object with several stored values is followed by its members,
    /// each path starting with the value object's path.
    /// </summary>
    static abstract IReadOnlyList<OrmEntityMember> Members { get; }

    /// <summary>
    /// Gets the names of the properties that lead to other entities, in class order.
    /// </summary>
    static abstract IReadOnlyList<string> Navigations { get; }

    /// <summary>
    /// Creates an entity from its stored values. Every relationship is null, because none has been loaded.
    /// </summary>
    /// <param name="values">
    /// All stored values. A value object that is not required is null when all of its values are null.
    /// </param>
    /// <returns>The new entity.</returns>
    /// <exception cref="NotSupportedException">The class is abstract.</exception>
    static abstract TSelf Create(ReadOnlySpan<object?> values);

    /// <summary>
    /// Reads the stored values of an entity.
    /// </summary>
    /// <param name="entity">The entity to read.</param>
    /// <param name="values">Receives all stored values.</param>
    static abstract void GetValues(TSelf entity, Span<object?> values);

    /// <summary>
    /// Tells whether an entity has a value of its own for a member.
    /// </summary>
    /// <param name="entity">The entity to read.</param>
    /// <param name="index">The index of the stored value.</param>
    /// <returns>
    /// <see langword="false"/> when the entity was converted from a model without this member, and the member
    /// still has the value it was created with. Otherwise <see langword="true"/>.
    /// </returns>
    static abstract bool HasValue(TSelf entity, int index);

    /// <summary>
    /// Replaces the value of a property that is one stored value, such as the key of a related entity.
    /// </summary>
    /// <param name="entity">The entity to change.</param>
    /// <param name="index">The index of the stored value.</param>
    /// <param name="value">The new stored value.</param>
    /// <exception cref="NotSupportedException">The property has no setter, or it is a part of a value object.</exception>
    static abstract void SetValue(TSelf entity, int index, object? value);

    /// <summary>
    /// Reads a relationship.
    /// </summary>
    /// <param name="entity">The entity to read.</param>
    /// <param name="index">The index of the relationship.</param>
    /// <returns>The related entity, the collection of related entities, or <see langword="null"/>.</returns>
    static abstract object? GetNavigation(TSelf entity, int index);

    /// <summary>
    /// Replaces a relationship.
    /// </summary>
    /// <param name="entity">The entity to change.</param>
    /// <param name="index">The index of the relationship.</param>
    /// <param name="value">
    /// The related entity, a <see cref="List{T}"/> of the related entities, or <see langword="null"/>.
    /// </param>
    static abstract void SetNavigation(TSelf entity, int index, object? value);
}
