namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Tells what the next save does with an entity.
/// </summary>
internal enum SqlEntryState
{
    /// <summary>
    /// The stored values are known, so a save writes what differs from them.
    /// </summary>
    Loaded,

    /// <summary>
    /// The entity is new.
    /// </summary>
    Added,

    /// <summary>
    /// The entity is stored, but its stored values are not known. A save writes all values.
    /// </summary>
    Updated,

    /// <summary>
    /// The entity is removed. It was never stored when it has no stored key.
    /// </summary>
    Removed
}
