using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes what stores entities in a database, such as a table, a collection, a node, an edge or an entry.
/// </summary>
/// <remarks>
/// The class of the database has what only that database knows, such as the foreign keys of a table.
/// </remarks>
public interface IOrmStoreObject
{
    /// <summary>
    /// Gets the name in the database.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets its columns, fields or properties. A name occurs more than once when unrelated classes have a field of that name in
    /// one collection.
    /// </summary>
    IReadOnlyList<IOrmStoreMember> Members { get; }
}
