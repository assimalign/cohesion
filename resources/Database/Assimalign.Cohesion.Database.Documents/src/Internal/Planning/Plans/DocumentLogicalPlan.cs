using System.Collections.Generic;
using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Grouping: null when the select has neither GROUP BY nor an aggregate.
// OrdersByIdentity: the document id is the only ORDER BY key, so that reading the documents supplies the order.
internal sealed record DocumentLogicalPlan(OqlSelectExpression Query, IReadOnlyList<DocumentProjection> Projections, DocumentGrouping? Grouping,
    long? Limit, long Offset, IReadOnlySet<string>? UnnestVariables, bool OrdersByIdentity, IReadOnlyList<bool> ProjectedOrdering)
{
    internal bool IsGrouped => Grouping is not null;
}
