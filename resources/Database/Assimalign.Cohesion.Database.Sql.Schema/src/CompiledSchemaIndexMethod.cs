namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Identifies the access method of a compiled index.
/// </summary>
public enum CompiledSchemaIndexMethod
{
    /// <summary>
    /// Compares ordered keys.
    /// </summary>
    BTree = 0,

    /// <summary>
    /// Searches terms in character strings.
    /// </summary>
    FullText,
}
