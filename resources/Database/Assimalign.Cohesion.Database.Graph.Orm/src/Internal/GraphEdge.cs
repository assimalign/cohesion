using System.Collections.Generic;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

// Both navigations lead to nodes, so the edge runs from From.Target to To.Target.
// Without an edge class, From is the inverse of the declared navigation.
internal sealed record GraphEdge(string Name, IOrmEntityNavigation From, IOrmEntityNavigation To,
    IOrmEntityType? Entity, IReadOnlyList<GraphProperty> Properties);
