using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed record GraphPointAnchor(GraphIndexMetadata Index, GqlExpression Point,
    GqlExpression? Upper, GqlExpression? Radius)
{
    internal string Predicate => Radius is not null ? "distance" : Upper is not null ? "box" : "equality";
}
