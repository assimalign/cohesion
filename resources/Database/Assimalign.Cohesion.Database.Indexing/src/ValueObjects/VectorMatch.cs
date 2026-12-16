namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// A vector search match from an exact scan or an HNSW index.
/// </summary>
/// <param name="EntryReference">The model's unsigned reference to the matching entry.</param>
/// <param name="Distance">The distance from the query under the selected <see cref="VectorMetric"/>.
/// Smaller values rank first. The inner product metric uses the negated dot product.</param>
public readonly record struct VectorMatch(ulong EntryReference, double Distance);
