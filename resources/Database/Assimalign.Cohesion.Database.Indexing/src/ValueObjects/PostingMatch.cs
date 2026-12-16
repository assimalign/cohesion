namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// A visible posting ranked against a full-text query.
/// </summary>
/// <param name="EntryReference">The model's unsigned reference to the matching document version.</param>
/// <param name="Rank">The document's score under the requested ranking and normalization rules. Higher scores rank first.</param>
/// <param name="RequiresRecheck">Whether the caller must verify the query against the document before accepting the match.</param>
public readonly record struct PostingMatch(ulong EntryReference, float Rank, bool RequiresRecheck);
