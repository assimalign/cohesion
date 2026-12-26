namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A binding's constant access path and restriction over the stable joined ordinals.</summary>
internal record SqlJoinInput(SqlAccessPath Access, SqlBoundExpression? Filter);

/// <summary>
/// A derived input whose further restriction waits until its text is known to be valid.
/// </summary>
internal sealed record SqlDerivedTextInput(SqlAccessPath Access, SqlBoundExpression? Filter, SqlBoundExpression TextFilter)
    : SqlJoinInput(Access, Filter);
