namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Identifies the access method in a CREATE INDEX statement.
/// </summary>
public enum SqlIndexMethod
{
    /// <summary>
    /// An ordered B-tree.
    /// </summary>
    BTree,

    /// <summary>
    /// Independently analyzed text columns.
    /// </summary>
    FullText,

    /// <summary>
    /// A single geometry or geography column.
    /// </summary>
    Spatial,
}
