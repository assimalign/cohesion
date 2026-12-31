using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes what an application stores in one database. <see cref="Entities"/> and <see cref="Relationships"/> are the
/// application layer, and <see cref="StoreObjects"/> is the data layer.
/// </summary>
public interface IOrmModel
{
    /// <summary>
    /// Gets the entities in the order in which the application declared them.
    /// </summary>
    IReadOnlyList<IOrmEntity> Entities { get; }

    /// <summary>
    /// Gets each relationship once, as the navigation that declared it. Its
    /// <see cref="IOrmEntityNavigation.Inverse"/> leads back from the other side.
    /// </summary>
    IReadOnlyList<IOrmEntityNavigation> Relationships { get; }

    /// <summary>
    /// Gets each table, collection, node, edge or entry once, also one that only connects entities, such as a join table.
    /// </summary>
    IReadOnlyList<IOrmStoreObject> StoreObjects { get; }
}
