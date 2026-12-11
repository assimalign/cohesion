namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Physical ranking statistics captured together under the structure read latch.
/// </summary>
/// <param name="PostingCount">Stored versions for the requested term.</param>
/// <param name="EntryCount">Stored document versions, including documents without terms.</param>
/// <param name="TotalDocumentLength">Sum of the lengths of the stored document versions.</param>
public readonly record struct PostingCounters(long PostingCount, long EntryCount, long TotalDocumentLength);
