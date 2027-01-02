namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Says what one row of <c>dbo.__cohesion_changes</c> records. The member name is the stored text.
/// </summary>
internal enum SqlChangeOutcome
{
    /// <summary>
    /// The change set ran for the first time, or again after a rollback.
    /// </summary>
    Applied,

    /// <summary>
    /// A change set marked as run-on-change ran again because its SQL changed.
    /// </summary>
    Reapplied,

    /// <summary>
    /// The database already had the change when the log was introduced, so its SQL did not run.
    /// </summary>
    Adopted,

    /// <summary>
    /// The recorded rollback SQL ran.
    /// </summary>
    RolledBack,

    /// <summary>
    /// A declaration matched the rehearsed log.
    /// </summary>
    Checked,

    /// <summary>
    /// An automatic migration ran before the document was recorded.
    /// </summary>
    Migrated,
}
