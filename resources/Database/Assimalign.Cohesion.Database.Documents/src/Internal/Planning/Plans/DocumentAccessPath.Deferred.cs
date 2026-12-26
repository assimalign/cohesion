using System.Collections.Generic;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Values that are known only while the statement runs. The access is chosen again with them: once for
// the statement when subqueries supply the lists of IN conditions, and for each run of a subquery whose
// condition compares with a document around it. Input is the choice without them.
internal sealed record DocumentDeferredPath(DocumentAccessPath Input, IReadOnlyList<OqlInExpression> Lists,
    bool HasOuterValues, DocumentLogicalPlan? Logical, IReadOnlySet<string>? OuterNames) : DocumentAccessPath
{
    // Whether Logical has a list that the statement did not write: the ids of joined documents.
    internal bool IsLimitedByJoin { get; init; }
}
