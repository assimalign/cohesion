using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed record DocumentSpatialRangePath(DocumentIndexMetadata Index, OqlCallExpression Predicate) : DocumentAccessPath;

internal sealed record DocumentSpatialNearestPath(DocumentIndexMetadata Index, OqlCallExpression Distance, int Count) : DocumentAccessPath
{
    internal const int MaxCount = 4096;
}

// Only descriptions need to keep an exact evaluation reason.
internal sealed record DocumentExactSpatialPath(DocumentAccessPath Input, string Reason) : DocumentAccessPath
{
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal bool Geo { get; init; }
}
