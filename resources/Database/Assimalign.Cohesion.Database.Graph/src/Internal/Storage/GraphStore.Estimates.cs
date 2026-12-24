using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    internal Action? OnIndexDefinitionRead { get; set; }

    // The live postings of a relationship type, as EstimateLabelCount counts those of a label.
    internal long EstimateRelationshipTypeCount(string type)
    {
        lock (_sync)
        {
            return _relationshipTypeTokens.TryGetValue(type, out var tokens) ? _relationshipTypePostings.Sum(tokens) : 0;
        }
    }

    internal IReadOnlyList<(string Label, string Property, ulong Id, bool Text)> GetIndexIdentities(TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Definitions(snapshot).Select(definition => (definition.Label!, definition.PropertyKey!, definition.Id, definition.Revision == 1)).ToArray();
    }

    internal long EstimateIndexCount(ulong indexId, string label, object value, TransactionSnapshot snapshot, CancellationToken token)
    {
        if (!GraphRecordCodec.TryKey(value, out var key)) { return 0; }
        var count = ResolveIndex(indexId).CountRange(snapshot,
            new IndexKeyRange(Composite(key, 0), Composite(key, ulong.MaxValue), true, true),
            entryLimit: 512, pageLimit: 32, cancellationToken: token);
        // An incomplete prefix must not masquerade as a selective exact count. The label's
        // estimate is a conservative fallback, including numeric projection collisions.
        return count.IsComplete ? count.Count : Math.Max(count.Count + 1, EstimateLabelCount(label));
    }
}
