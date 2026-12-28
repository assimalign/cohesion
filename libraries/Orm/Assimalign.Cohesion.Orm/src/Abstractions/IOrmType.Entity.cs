using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes an entity class identified by a key.
/// </summary>
public interface IOrmEntityType : IOrmComplexType
{
    /// <summary>
    /// Gets the class name without its <c>Entity</c> suffix.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets the nearest declared base entity stored with this one, or <see langword="null"/> when this entity
    /// has a place of its own. Inherited members, values, navigations and the key are shared with the base.
    /// </summary>
    IOrmEntityType? BaseType { get; }

    /// <summary>
    /// Gets a flat list of stored values. A direct value is the same object as in <see cref="IOrmComplexType.Members"/>.
    /// A value inside a value object has its own member named by its path, such as <c>Info.Surname</c>. It is required
    /// only when every step is required. A database attaches its columns, fields or properties to these members.
    /// </summary>
    IReadOnlyList<IOrmTypeMember> Values { get; }

    /// <summary>
    /// Gets the ordered key parts. Each is an item of <see cref="Values"/> or a navigation whose reference this
    /// entity holds. A value object in the key contributes each of its values.
    /// </summary>
    IReadOnlyList<IOrmTypeMember> Key { get; }

    /// <summary>
    /// Gets the item of <see cref="Values"/> that counts the changes of an entity, or <see langword="null"/> when nothing
    /// counts them. It is a required value, stored as <see cref="int"/> or <see cref="long"/>.
    /// </summary>
    IOrmTypeMember? Version { get; }

    /// <summary>
    /// Gets the navigations in both directions, with properties in class order followed by navigations without a property.
    /// </summary>
    IReadOnlyList<IOrmEntityNavigation> Navigations { get; }
}
