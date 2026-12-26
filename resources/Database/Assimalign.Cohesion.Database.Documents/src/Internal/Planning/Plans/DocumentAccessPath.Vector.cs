using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Input is the access without the graph. It reads the documents when the graph does not fill the page with
// MaxDocuments of them.
internal sealed record DocumentVectorPath(DocumentIndexMetadata Index, OqlExpression Query, int Count, bool Filtered,
    DocumentAccessPath Input, long MaxDocuments) : DocumentAccessPath
{
    internal const int MaxVisits = 20_000;
    internal int Breadth => System.Math.Max(Filtered ? 4096 : 200, Count);
}

// EXPLAIN alone retains the reason alongside the ordinary exact access path.
internal sealed record DocumentExactDistancePath(DocumentAccessPath Input, string Reason) : DocumentAccessPath;
