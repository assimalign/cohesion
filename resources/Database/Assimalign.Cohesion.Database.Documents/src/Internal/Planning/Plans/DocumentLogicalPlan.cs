using System.Collections.Generic;
using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Grouping: null when the select has neither GROUP BY nor an aggregate.
// OrdersByIdentity: the document id is the only ORDER BY key, so that reading the documents supplies the order.
internal sealed record DocumentLogicalPlan(OqlSelectExpression Query, IReadOnlyList<DocumentProjection> Projections, DocumentGrouping? Grouping,
    long? Limit, long Offset, IReadOnlySet<string>? UnnestVariables, bool OrdersByIdentity, IReadOnlyList<bool> ProjectedOrdering)
{
    internal bool IsGrouped => Grouping is not null;

    // False when the catalog alone answers the select, so that no document is read.
    internal bool ReadsContent { get; init; } = true;

    // EXISTS asks only whether there is a row. The first one that is found answers that, whatever the order.
    internal bool AsksForAnyRow { get; init; }

    // Set for the ids that a join limits its source with. Reading more documents than this for them costs more
    // than they save, so they are given up then.
    internal int MostRows { get; init; } = int.MaxValue;

    internal bool IsLimitOfJoin => MostRows < int.MaxValue;
}
