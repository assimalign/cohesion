using System.Collections.Generic;
using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// OrdersByIdentity: the document id is the only ORDER BY key, so that reading the documents supplies the order.
internal sealed record DocumentLogicalPlan(OqlSelectExpression Query, IReadOnlyList<DocumentProjection> Projections, bool IsGrouped,
    long? Limit, long Offset, IReadOnlySet<string>? UnnestVariables, bool OrdersByIdentity, IReadOnlyList<bool> ProjectedOrdering);
