namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// The physical structure backing an index.
/// </summary>
public enum IndexKind : byte
{
    /// <summary>
    /// A B+Tree: ordered keys, point and range lookups, forward and reverse scans.
    /// The default structure.
    /// </summary>
    BTree = 0,

    /// <summary>
    /// A hash table: point lookups only, no ordering. Post-MVP.
    /// </summary>
    Hash,

    /// <summary>
    /// A term dictionary and its compressed, versioned posting lists.
    /// </summary>
    Posting = 2,

    /// <summary>
    /// A hierarchical navigable small-world graph for approximate nearest-neighbor search.
    /// </summary>
    Hnsw = 3,
}
