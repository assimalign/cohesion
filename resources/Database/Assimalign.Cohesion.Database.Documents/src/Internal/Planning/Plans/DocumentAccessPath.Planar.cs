using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed record DocumentSpatialRangePath(DocumentIndexMetadata Index, OqlCallExpression Predicate) : DocumentAccessPath;

// Input is the access without the distance. It reads the documents when the search stops before the page is
// full, which it does when it has read MaxDocuments of them.
internal sealed record DocumentSpatialNearestPath(DocumentIndexMetadata Index, OqlCallExpression Distance, int Count,
    DocumentAccessPath Input, long MaxDocuments) : DocumentAccessPath
{
    internal const int MaxCount = 4096;
}

// Only descriptions need to keep an exact evaluation reason.
internal sealed record DocumentExactSpatialPath(DocumentAccessPath Input, string Reason) : DocumentAccessPath
{
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal bool Geo { get; init; }
}
