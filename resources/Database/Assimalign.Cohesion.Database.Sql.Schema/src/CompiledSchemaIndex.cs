using System.Collections.Generic;
using System.Text.Json.Serialization;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Describes a compiled secondary index.
/// </summary>
/// <param name="Name">The stable index name.</param>
/// <param name="Columns">The ordered index columns.</param>
/// <param name="IsUnique">Whether the index enforces uniqueness.</param>
/// <param name="Predicate">The optional SQL row predicate that the engine binds when it creates the index.</param>
/// <param name="KeyOrders">Effective B-tree key orders. Omission means ASC NULLS FIRST.</param>
/// <param name="Method">The index access method.</param>
/// <param name="IncludedColumns">The non-key columns stored in each B-tree entry.</param>
/// <param name="FullTextConfiguration">The analyzer name for a full-text index.</param>
public sealed record CompiledSchemaIndex(
    string Name,
    IReadOnlyList<string> Columns,
    bool IsUnique = false,
    string? Predicate = null,
    IReadOnlyList<CompiledSchemaIndexKeyOrder>? KeyOrders = null,
    [property: JsonRequired] CompiledSchemaIndexMethod Method = CompiledSchemaIndexMethod.BTree,
    IReadOnlyList<string>? IncludedColumns = null,
    [property: JsonRequired] string? FullTextConfiguration = null)
{
    /// <summary>
    /// What created this object. Objects from a compiled schema are
    /// <see cref="DatabaseObjectOwner.Schema"/> and are refused to ad-hoc DDL.
    /// Ad-hoc statements may freely change their own ad-hoc objects.
    /// </summary>
    public DatabaseObjectOwner Owner { get; } = DatabaseObjectOwner.Schema;

    /// <summary>Gets the immutable ordered index columns.</summary>
    public IReadOnlyList<string> Columns { get; } = CompiledSchemaSnapshots.Copy(Columns);

    /// <summary>
    /// Gets the effective order of each B-tree key. Full-text indexes have no key orders.
    /// </summary>
    public IReadOnlyList<CompiledSchemaIndexKeyOrder> KeyOrders { get; } = CompiledSchemaSnapshots.Copy(
        KeyOrders ?? (Method == CompiledSchemaIndexMethod.FullText ? [] : new CompiledSchemaIndexKeyOrder[Columns.Count]));

    /// <summary>
    /// Gets the included columns in declaration order.
    /// </summary>
    [JsonInclude, JsonRequired]
    public IReadOnlyList<string> IncludedColumns
    {
        get;
        internal init => field = CompiledSchemaSnapshots.Copy(value);
    } = CompiledSchemaSnapshots.Copy(IncludedColumns ?? []);
}
