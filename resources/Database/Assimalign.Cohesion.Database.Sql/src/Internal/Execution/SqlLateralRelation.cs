using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A parameterized derived relation whose input row supplies these sibling bindings.
/// </summary>
internal sealed record SqlLateralRelation : SqlDerivedRelation
{
    internal SqlLateralRelation(SqlDerivedRelation derived, int scopeId,
        IReadOnlyList<string> outerReferences, int[] outerColumns)
        : base(derived)
    {
        ScopeId = scopeId;
        OuterReferences = outerReferences;
        OuterColumns = outerColumns;
    }

    internal int ScopeId { get; }
    internal IReadOnlyList<string> OuterReferences { get; }
    internal IReadOnlyList<int> OuterColumns { get; }
}
