using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes the classes an application stores in one database and how they relate, independently of how they are stored.
/// </summary>
public interface IOrmModel
{
    /// <summary>
    /// Gets each type once. Each entity in declaration order is followed by the types of its members, depth first.
    /// A generic value object counts twice when its type arguments differ only in whether they may be null.
    /// </summary>
    IReadOnlyList<IOrmType> Types { get; }

    /// <summary>
    /// Gets the entities in the order in which the application declared them.
    /// </summary>
    IReadOnlyList<IOrmEntityType> Entities { get; }

    /// <summary>
    /// Gets each relationship once, as the navigation that declared it. Its
    /// <see cref="IOrmEntityNavigation.Inverse"/> leads back from the other side.
    /// </summary>
    IReadOnlyList<IOrmEntityNavigation> Relationships { get; }
}
