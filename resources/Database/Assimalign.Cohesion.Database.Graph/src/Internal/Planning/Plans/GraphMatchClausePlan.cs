using System.Collections.Generic;
using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed record GraphMatchClausePlan(IReadOnlyList<GraphPathPlan> Paths, GqlStage Stage,
    bool Optional, IReadOnlyList<string> NewVariables, bool MatchesNothing)
{
    internal GqlExpression? Predicate => (Stage as GqlMatchStage)?.Clause.Predicate;
}
