namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes a value, a value object or a navigation.
/// </summary>
public interface IOrmTypeMember
{
    /// <summary>
    /// Gets the property name, the path of a flattened value, the name given to <c>HasDiscriminator</c> when no
    /// property holds the discriminator, or the target name of a navigation without a property.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets the type of the member. For a navigation this is its target entity.
    /// </summary>
    IOrmType Type { get; }

    /// <summary>
    /// Gets whether the member always has a value, because its type does not allow null.
    /// A navigation is required only when it belongs to the key.
    /// </summary>
    bool IsRequired { get; }
}
