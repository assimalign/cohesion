namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Describes a column, a field or a property of an <see cref="IOrmStoreObject"/>.
/// </summary>
public interface IOrmStoreMember
{
    /// <summary>
    /// Gets the name in the database.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets the member of the entity that it stores, or <see langword="null"/> when no entity has one for it, as in a join table.
    /// When several entities share it, this is the member of the first one.
    /// </summary>
    IOrmEntityMember? Member { get; }
}
