using System.Collections.Generic;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Subqueries supply the lists of these IN conditions, so their values are known only while the
// statement runs. The access is chosen again once they have been read. Input is the choice without them.
internal sealed record DocumentDeferredPath(DocumentAccessPath Input, IReadOnlyList<OqlInExpression> Lists,
    DocumentLogicalPlan? Logical, IReadOnlySet<string>? OuterNames) : DocumentAccessPath;
