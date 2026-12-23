namespace Assimalign.Cohesion.Database.Graph.Schema;

/// <summary>
/// The similarity measure used to rank vector index results.
/// </summary>
public enum GraphVectorSimilarity : byte
{
    /// <summary>
    /// Compare vector directions.
    /// </summary>
    Cosine = 0,

    /// <summary>
    /// Compare Euclidean distances.
    /// </summary>
    Euclidean = 1
}
