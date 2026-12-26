using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// An equality between a value of a table's row and a value of an enclosing query's row.
/// </summary>
/// <param name="Inner">The value of the table's row. It cannot fail.</param>
/// <param name="Outer">The value of the enclosing row. It reads no column of the table.</param>
/// <param name="Collation">The collation of the comparison.</param>
/// <param name="MatchesNull">Whether two NULL values are equal, as for <c>IS NOT DISTINCT FROM</c>.</param>
internal sealed record SqlRowKey(SqlBoundExpression Inner, SqlBoundExpression Outer, Collation Collation, bool MatchesNull);
