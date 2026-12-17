using System.Collections.Generic;

using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed record GraphSearchPlan(GqlSearchClause Search, GraphIndexMetadata Index, int? Limit,
    GqlMatchStage Match, IReadOnlyList<string> Variables, bool Empty)
    : GraphMatchClausePlan([], Match, false, Variables, Empty);
