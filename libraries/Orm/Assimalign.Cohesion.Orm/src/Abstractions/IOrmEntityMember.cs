using System;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes a member of an entity class: a stored value or a navigation.
/// </summary>
/// <remarks>
/// <see cref="OrmEntityMember"/> is what the build writes about a value of the class. It does not implement this interface.
/// </remarks>
public interface IOrmEntityMember
{
    /// <summary>
    /// Gets the property name, the path of a value inside a value object, or the target name of a navigation without a property.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets the type of the value without the <see cref="Nullable{T}"/> wrapper, or the class that a navigation leads to.
    /// </summary>
    Type Type { get; }

    /// <summary>
    /// Gets the type in which the value is stored. For a <c>UserId</c> wrapping a <see cref="Guid"/> this is
    /// <see cref="Guid"/>. For an unwrapped value, including an enum, it is <see cref="Type"/>. It is <see langword="null"/>
    /// for a navigation, which stores the key of the related entity.
    /// </summary>
    Type? StoredType { get; }

    /// <summary>
    /// Gets whether the member always has a value, because its type does not allow null.
    /// A navigation is required only when it belongs to the key.
    /// </summary>
    bool IsRequired { get; }
}
