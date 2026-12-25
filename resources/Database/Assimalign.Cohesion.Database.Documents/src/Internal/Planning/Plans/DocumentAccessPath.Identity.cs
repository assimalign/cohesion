using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// The predicate names the documents: distinct ids in ordinal order. No id means no document.
internal sealed record DocumentIdentityPath(IReadOnlyList<string> Ids) : DocumentAccessPath;
