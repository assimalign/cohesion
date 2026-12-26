using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Input preserves the ordinary access choice for fallback/intersection execution. Without a candidate the
// index supplies no order: its entries are read one after the other until EXISTS has a row.
internal sealed record DocumentOrderingPath(DocumentAccessPath Input,
    IReadOnlyList<DocumentOrderedIndexCandidate> Candidates, DocumentOrderedIndexCandidate? Consumed) : DocumentAccessPath;

internal sealed record DocumentOrderedIndexCandidate(DocumentIndexPath Path, DocumentOrderEligibility Ordering);

// Consumption finishes each equal ORDER BY prefix bucket, including trailing
// physical components, then emits its documents in ordinal identity order before paging.
internal readonly record struct DocumentOrderEligibility(bool Eligible, string Reason, bool Reverse = false,
    int EqualityKeys = 0, int OrderPrefixKeys = 0);
