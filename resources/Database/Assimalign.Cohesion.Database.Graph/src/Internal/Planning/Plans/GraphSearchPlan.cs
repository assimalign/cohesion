using System.Collections.Generic;

using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed record GraphSearchPlan(GqlSearchClause Search, GraphIndexMetadata Index, int? Limit,
    GqlMatchStage Match, IReadOnlyList<string> Variables, bool Empty)
    : GraphMatchClausePlan([], Match, false, Variables, Empty)
{
    private static bool HasLabels(GqlNodePattern node)
        => node.LabelExpression is not null || node.Labels.Count != 0;

    internal bool HasEndpointLabels
    {
        get
        {
            var path = Match.Clause.Paths[0];
            return path.Relationships.Count != 0 && (HasLabels(path.Nodes[0]) || HasLabels(path.Nodes[1]));
        }
    }

    internal bool HasScanFilter
    {
        get
        {
            var path = Match.Clause.Paths[0];
            return Search.Predicate is not null || (path.Relationships.Count == 0
                ? HasLabels(path.Nodes[0])
                : HasEndpointLabels || path.Relationships[0].LabelExpression is not null || path.Relationships[0].Type is not null);
        }
    }
}
