namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Describes one stored value in a row of an entity.
/// </summary>
/// <param name="Path">The path of the property, or the name of the relationship for a foreign key without a property.</param>
/// <param name="Table">The entity's own table or its second table.</param>
/// <param name="Column">The column name.</param>
/// <param name="Mapping">The conversion of the property, or of the key it refers to.</param>
/// <param name="IsRequired">Whether every row has a value.</param>
internal sealed record SqlSlot(string Path, SqlTable Table, string Column, SqlMapping Mapping, bool IsRequired)
{
    public override string ToString() => $"{Table.Entity!.Type.Name}.{Path}";
}
