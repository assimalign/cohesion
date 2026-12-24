namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Names what a save does with a row. What can go first comes first, because it can free a value that only one row can have.
/// </summary>
internal enum SqlRowAction
{
    Delete,

    Update,

    /// <summary>
    /// Inserts the row, or updates it when it is there.
    /// </summary>
    Merge,

    Insert
}
