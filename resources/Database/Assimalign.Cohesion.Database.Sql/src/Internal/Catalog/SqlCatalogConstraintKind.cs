namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Identifies a persisted relational constraint. Unique constraints use unique indexes.
/// </summary>
internal enum SqlCatalogConstraintKind : byte
{
    /// <summary>
    /// A foreign key requiring a matching referenced row.
    /// </summary>
    Reference = 0,
    /// <summary>
    /// A Boolean expression checked for each written row.
    /// </summary>
    Check,
}
