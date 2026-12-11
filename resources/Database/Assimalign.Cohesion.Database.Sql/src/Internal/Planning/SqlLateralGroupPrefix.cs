using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The parser represents an aliased join group as a derived SELECT *. The preceding inputs
/// are available inside its LATERAL members, without becoming enclosing names for its ON
/// predicates or its ordinary derived members. Group binding shares the dependency ledger.
/// </summary>
internal sealed class SqlLateralGroupPrefix : HashSet<int>
{
    internal SqlLateralGroupPrefix(SqlSelectExpression owner, SqlLateralScope scope)
    {
        Owner = owner;
        Scope = scope;
    }

    internal SqlSelectExpression Owner { get; }
    internal SqlLateralScope Scope { get; }
}
