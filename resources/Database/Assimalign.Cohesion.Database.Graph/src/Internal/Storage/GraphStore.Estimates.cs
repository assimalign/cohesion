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

    internal long EstimateRelationshipTypeCount(string type)
        => EstimatePostings(_relationshipTypeTokens, type, _relationshipTypePostings);

    internal IReadOnlyList<(string Label, string Property, ulong Id, bool Text)> GetIndexIdentities(TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Definitions(snapshot).Select(definition => (definition.Label!, definition.PropertyKey!, definition.Id, definition.Revision == 1)).ToArray();
    }

    internal long EstimateIndexCount(ulong indexId, string label, object value, TransactionSnapshot snapshot, CancellationToken token)
    {
        var key = GraphRecordCodec.Key(value);
        var count = ResolveIndex(indexId).CountRange(snapshot,
            new IndexKeyRange(Composite(key, 0), Composite(key, ulong.MaxValue), true, true),
            entryLimit: 512, pageLimit: 32, cancellationToken: token);
        // An incomplete prefix must not masquerade as a selective exact count. The label's
        // estimate is a conservative fallback. Values that share a key count together.
        return count.IsComplete ? count.Count : Math.Max(count.Count + 1, EstimateLabelCount(label));
    }
}
