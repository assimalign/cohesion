using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal abstract record DocumentAccessPath
{
    // The ids to which the predicate limits the documents, or null. An index leaves the others out
    // before they are read, and without an index only this part of the collection is read.
    internal RecordNameRange? IdentityRange { get; init; }
}
