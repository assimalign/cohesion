using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed record DocumentPlanarRangePath(DocumentIndexMetadata Index, OqlCallExpression Predicate) : DocumentAccessPath;

internal sealed record DocumentPlanarNearestPath(DocumentIndexMetadata Index, OqlCallExpression Distance, int Count,
    bool InferTypes) : DocumentAccessPath
{
    internal const int MaxCount = 4096;

    internal static bool NeedsInference(DocumentProjection projection) =>
        projection.Expression is OqlStarExpression ||
        projection.Type == DatabaseType.Null && projection.Expression is not
            (OqlLiteralExpression { Value: null or JsonElement { ValueKind: JsonValueKind.Null } } or OqlMissingExpression);
}

// Only descriptions need to keep an exact evaluation reason.
internal sealed record DocumentExactPlanarPath(DocumentAccessPath Input, string Reason) : DocumentAccessPath;
