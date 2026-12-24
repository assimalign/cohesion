using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes what the build knows about an entity class. The source generator implements this interface for every
/// class marked with <see cref="OrmEntityAttribute"/>. Applications never implement it by hand.
/// </summary>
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
}
