using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Storage;

public sealed partial class GraphStore
{
    private volatile bool _hasPointIndexes;
    internal bool HasPointIndexes => _hasPointIndexes;

    internal Func<string, TransactionSnapshot, GraphRecord, IndexKey?>? ReadPointKey { get; set; }

    private IndexKey? PointKey(string name, TransactionSnapshot snapshot, GraphRecord record)
        => (ReadPointKey ?? throw new InvalidOperationException(ErrorMessages.TextIndexKindInvalid))(name, snapshot, record);

    internal async ValueTask CreatePointIndexAsync(string name, string owner, bool relationship,
        TransactionContext context, Action<int> visit, Action<long> reserve, CancellationToken token)
    {
        using var mutation = await EnterMutationAsync(context, token).ConfigureAwait(false);
        context = mutation.RefreshSnapshot(context);
        var snapshot = Latest(context);
        ulong id;
        do { id = (ulong)_storage.ReserveTransactionSequence(); } while (id <= 2);
        var definition = new GraphRecord(3, id, Label: name, PropertyKey: "", Revision: 4);
        byte[] bytes = await EncodeAsync(definition, context.Sequence).ConfigureAwait(false);
        reserve(4096L + bytes.Length);
        var entries = new List<(Reference Reference, IndexKey Key)>();
        void Stage(byte kind, ulong element)
        {
            var found = Find(kind, element, snapshot)!.Value;
            if (PointKey(name, snapshot, found.Record) is not { } key) { return; }
            visit(1);
            reserve(64L + key.Length);
            if (entries.Count == entries.Capacity)
            {
                int capacity = entries.Capacity == 0 ? 4 : checked(entries.Capacity * 2);
                reserve(24 + 48L * (capacity - entries.Capacity));
                entries.Capacity = capacity;
            }
            entries.Add((found.Reference, key));
        }
        if (relationship)
        {
            foreach (var edge in StreamRelationshipTypes([owner], snapshot, token, () => visit(1), reserve)) { Stage(2, edge.Id); }
        }
        else
        {
            foreach (var node in StreamLabels([owner], snapshot, token, () => visit(1), reserve)) { Stage(1, node.Id); }
        }
        await BuildTreeAsync(definition, bytes, entries, context, reserve, token).ConfigureAwait(false);
    }

    internal BTreeIndex? FindPointIndex(string name, TransactionSnapshot snapshot)
        => SearchDefinition(name, snapshot, 4) is { } found ? ResolveIndex(found.Record.Id) : null;
}
