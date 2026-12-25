namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed record DocumentScanPath : DocumentAccessPath
{
    // The documents of the range, whichever snapshot sees them. Null for the whole collection.
    internal (int Count, bool IsExact)? Estimate { get; init; }
}
