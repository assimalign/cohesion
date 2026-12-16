namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// The highest-ranked matches scored by <see cref="PostingIndex.FindTopK"/> and the search's completion status.
/// </summary>
/// <param name="Matches">The best matches scored, ordered by descending rank, then ascending unsigned entry reference.</param>
/// <param name="StoppedAtBound">Whether a visit or memory limit stopped the search before it could score all candidates.</param>
public readonly record struct PostingTopKResult(PostingMatch[] Matches, bool StoppedAtBound);
