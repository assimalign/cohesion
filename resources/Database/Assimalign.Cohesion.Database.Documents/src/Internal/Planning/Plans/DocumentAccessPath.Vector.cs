using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed record DocumentVectorPath(DocumentIndexMetadata Index, OqlExpression Query, int Count, bool Filtered) : DocumentAccessPath
{
    internal const int MaxVisits = 20_000;
    internal int Breadth => System.Math.Max(Filtered ? 4096 : 200, Count);
}

// EXPLAIN alone retains the reason alongside the ordinary exact access path.
internal sealed record DocumentExactDistancePath(DocumentAccessPath Input, string Reason) : DocumentAccessPath;
