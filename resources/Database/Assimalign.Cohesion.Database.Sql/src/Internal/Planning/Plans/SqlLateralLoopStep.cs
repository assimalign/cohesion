using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A written join whose right subtree consumes parameter values supplied by its left subtree.
/// </summary>
internal sealed record SqlLateralLoopStep : SqlJoinStep
{
    internal SqlLateralLoopStep(SqlJoinStep step, IReadOnlyList<string> outerReferences)
        : base(step.Binding, step.Kind, step.Condition, null)
    {
        OuterReferences = outerReferences;
    }

    internal IReadOnlyList<string> OuterReferences { get; }
}
