namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Tells why a save failed. Nothing was stored, except possibly with <see cref="OutcomeUnknown"/>.
/// </summary>
public enum OrmErrorCode
{
    /// <summary>
    /// The database refused the changes for a reason that has no code of its own.
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// A new entity has the key of a stored one, or another value that only one entity can have.
    /// </summary>
    AlreadyExists,

    /// <summary>
    /// An entity to change or remove is not stored, or not any more.
    /// </summary>
    NotFound,

    /// <summary>
    /// An entity cannot be removed, because another one still refers to it.
    /// </summary>
    StillReferenced,

    /// <summary>
    /// An entity refers to one that is not stored.
    /// </summary>
    ReferenceNotFound,

    /// <summary>
    /// A value is null, and the entity or the database needs one.
    /// </summary>
    ValueMissing,

    /// <summary>
    /// Other saves changed the same entities at the same time. Saving again can succeed.
    /// </summary>
    Conflict,

    /// <summary>
    /// The database could not be reached. Saving again can succeed.
    /// </summary>
    Unavailable,

    /// <summary>
    /// The connection was lost before the database confirmed the changes, so they may or may not be stored.
    /// </summary>
    OutcomeUnknown,

    /// <summary>
    /// Another save changed the entity after this version of it was read. Saving again fails too, because what was read is
    /// outdated: read the entity again, and decide what to do with both changes.
    /// </summary>
    Outdated
}
