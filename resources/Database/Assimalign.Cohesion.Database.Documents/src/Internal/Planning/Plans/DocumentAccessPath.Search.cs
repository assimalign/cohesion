using System.Collections.Generic;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed record DocumentSearchPath(IReadOnlyList<DocumentSearchInput> Inputs,
    IReadOnlyDictionary<OqlCallExpression, string> Scores, bool RankOrdered, int? TopK, long QueryBytes) : DocumentAccessPath;

internal sealed record DocumentSearchInput(OqlCallExpression Predicate, string Alias, bool Joined,
    DocumentIndexMetadata Index, TextQuery Query, bool Mandatory);
