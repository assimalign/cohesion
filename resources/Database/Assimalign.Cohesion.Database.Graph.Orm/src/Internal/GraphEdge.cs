using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm.Graph.Internal;

// Both navigations lead to nodes, so the edge runs from From.Target to To.Target.
// Without an edge class, From is the inverse of the declared navigation.
internal sealed record GraphEdge(string Name, IOrmEntityNavigation From, IOrmEntityNavigation To,
    IOrmEntityType? Entity, IReadOnlyList<GraphProperty> Properties);
