namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Identifies a distance for ordering dense vector neighbors. Numeric identities are reserved
/// for persisted index definitions. Smaller distances precede larger distances.
/// </summary>
public enum VectorMetric : byte
{
    /// <summary>Euclidean distance.</summary>
    L2 = 1,

    /// <summary>One minus cosine similarity, or positive infinity for a zero norm.</summary>
    Cosine = 2,

    /// <summary>Negative inner product.</summary>
    InnerProduct = 3,

    /// <summary>Manhattan distance.</summary>
    L1 = 4,
}
