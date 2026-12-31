using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes an entity class of the application, which has a key, and leads to what stores it.
/// </summary>
/// <remarks>
/// The class itself does not implement this interface, but <see cref="IOrmEntity{TSelf}"/>.
/// </remarks>
public interface IOrmEntity
{
    /// <summary>
    /// Gets the class.
    /// </summary>
    Type Type { get; }

    /// <summary>
    /// Gets the class name without its <c>Entity</c> suffix.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets the nearest declared base entity stored with this one, or <see langword="null"/> when this entity
    /// has a place of its own. Inherited values, navigations and the key are shared with the base.
    /// </summary>
    IOrmEntity? BaseEntity { get; }

    /// <summary>
    /// Gets the stored values in class order. A value inside a value object is named by its path, such as
    /// <c>Info.Surname</c>, and is required only when every step is required. A database attaches its columns, fields or
    /// properties to these members.
    /// </summary>
    IReadOnlyList<IOrmEntityMember> Values { get; }

    /// <summary>
    /// Gets the ordered key parts. Each is an item of <see cref="Values"/> or a navigation whose reference this
    /// entity holds. A value object in the key contributes each of its values.
    /// </summary>
    IReadOnlyList<IOrmEntityMember> Key { get; }

    /// <summary>
    /// Gets the item of <see cref="Values"/> that counts the changes of an entity, or <see langword="null"/> when nothing
    /// counts them. It is a required value, stored as <see cref="int"/> or <see cref="long"/>.
    /// </summary>
    IOrmEntityMember? Version { get; }

    /// <summary>
    /// Gets the navigations in both directions, with properties in class order followed by navigations without a property.
    /// </summary>
    IReadOnlyList<IOrmEntityNavigation> Navigations { get; }

    /// <summary>
    /// Gets what stores the entity. The first one has the references of the entity as well as its key. Only SQL can spread an
    /// entity over several, and all others have one.
    /// </summary>
    /// <remarks>
    /// It is empty in the model that a builder passes to its database, because the database decides what stores the entity.
    /// </remarks>
    IReadOnlyList<IOrmStoreObject> StoreObjects { get; }
}
