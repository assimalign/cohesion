using System.Collections.Generic;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Input is the choice without the searches. It reads the documents when no search has to be true for
// every row. Otherwise the hits are read, without those that a smaller Input leaves out.
internal sealed record DocumentSearchPath(DocumentAccessPath Input, IReadOnlyList<DocumentSearchInput> Inputs,
    IReadOnlyDictionary<OqlCallExpression, string> Scores, bool RankOrdered, int? TopK, long QueryBytes) : DocumentAccessPath;

internal sealed record DocumentSearchInput(OqlCallExpression Predicate, string Alias, bool Joined,
    DocumentIndexMetadata Index, TextQuery Query, bool Mandatory);
