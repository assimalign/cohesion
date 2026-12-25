// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Tells what the next save does with an entity.
/// </summary>
internal enum EntityState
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
