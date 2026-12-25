using System.Collections.Generic;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

// Both navigations lead to nodes, so the edge runs from From.Target to To.Target.
// Without an edge class, From is the inverse of the declared navigation.
internal sealed record GraphEdge(string Name, IOrmEntityNavigation From, IOrmEntityNavigation To,
    IOrmEntityType? Entity, IReadOnlyList<GraphProperty> Properties)
{
    /// <summary>
    /// Finds out whether a relationship leads along this edge, in either direction.
    /// </summary>
    /// <param name="navigation">The relationship.</param>
    /// <returns>Whether it does. The edge of an edge class has four: from both nodes to the class, and back.</returns>
    public bool Has(IOrmEntityNavigation navigation)
        => navigation == From || navigation == To || navigation == From.Inverse || navigation == To.Inverse;
}
