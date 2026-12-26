using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The dependencies of a query that EXISTS runs. It marks the SELECT whose output nobody reads: names
/// and types of the output are checked, but a column of an enclosing row there is no dependency.
/// </summary>
internal sealed class SqlExistenceDependencies : HashSet<int>
{
    internal SqlExistenceDependencies(SqlSelectExpression query)
    {
        Query = query;
    }

    internal SqlSelectExpression Query { get; }
}
