using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// The documents that an index search keeps, and how far it goes. Reading the documents without the
/// index is better than a longer search.
/// </summary>
/// <param name="Ids">The ids to keep, or null for all of them.</param>
/// <param name="Entries">The most index entries to read.</param>
/// <param name="Bytes">The most memory for the list of the documents.</param>
internal readonly record struct DocumentSearchLimits(RecordNameRange? Ids, long Entries, long Bytes);
