using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The way from the rows that an index finds in a joined table to the rows of the join's start that join with them. Every
/// result of the join has a row in each table on the way.
/// </summary>
/// <param name="Binding">The joined table that the WHERE restricts.</param>
/// <param name="Start">The path to its rows.</param>
/// <param name="Steps">Each step takes the rows that pass its filter to the rows of another table with equal values. The last
/// step leads to the table that the join starts at.</param>
internal sealed record SqlJoinRoute(int Binding, SqlIndexSeekPath Start,
    IReadOnlyList<(SqlBoundExpression? Filter, SqlJoinIndexPath Seek)> Steps);
