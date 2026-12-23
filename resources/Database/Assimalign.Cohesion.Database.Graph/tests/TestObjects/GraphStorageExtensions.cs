using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

internal static class GraphStorageExtensions
{
    // A StorageStream keeps its handle and durability capabilities. Wrap an ordinary stream once.
    extension(GraphStorage)
    {
        internal static GraphStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name)
            => GraphStorage.Create(data, journal, backup, name, durability: null);

        internal static GraphStorage Create(Stream data, Stream journal, Stream backup, string name)
            => GraphStorage.Create(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), name, durability: null);

        internal static GraphStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen = false)
            => GraphStorage.Open(data, journal, backup, checkpointOnOpen, durability: null);

        internal static GraphStorage Open(Stream data, Stream journal, Stream backup, bool checkpointOnOpen = false)
            => GraphStorage.Open(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), checkpointOnOpen, durability: null);
    }

    extension(GraphStore store)
    {
        internal ValueTask CreateIndexAsync(string label, string propertyKey, TransactionContext context, CancellationToken cancellationToken = default)
            => store.CreateIndexAsync(label, propertyKey, context, null, null, cancellationToken, text: false);

        internal ValueTask DropIndexAsync(string label, string propertyKey, TransactionContext context, CancellationToken cancellationToken = default)
            => store.DropIndexAsync(label, propertyKey, context, cancellationToken, text: false);

        internal async ValueTask<IReadOnlyList<StoredGraphNode>> SearchIndexAsync(string label, string propertyKey, object? value,
            TransactionSnapshot snapshot, CancellationToken cancellationToken = default)
            => await store.StreamIndexAsync(label, propertyKey, value, snapshot, cancellationToken).ToArrayAsync(cancellationToken).ConfigureAwait(false);

        internal IReadOnlyList<StoredGraphIndex> GetIndexes(TransactionSnapshot snapshot)
            => store.GetIndexIdentities(snapshot).Select(index => new StoredGraphIndex(index.Label, index.Property, index.Text)).ToArray();

        internal IReadOnlyList<StoredGraphRelationship> ScanRelationshipTypes(IReadOnlyList<string> types, TransactionSnapshot snapshot, CancellationToken token)
            => store.StreamRelationshipTypes(types, snapshot, token).ToArray();

        internal IAsyncEnumerable<StoredGraphRelationship> GetIncidentAsync(ulong nodeId, GraphIncidentDirection direction,
            IReadOnlyCollection<Guid>? typeIds, TransactionSnapshot snapshot, CancellationToken cancellationToken = default)
            => store.StreamIncidentRangeAsync(nodeId, direction, typeIds, snapshot, null, cancellationToken);

        internal ValueTask<StoredGraphNode> CreateNodeAsync(StoredGraphNode node, IReadOnlyDictionary<string, Guid> labelIds,
            TransactionContext context, CancellationToken cancellationToken = default)
            => store.CreateNodeAsync(node, labelIds, context, cancellationToken, null, null);

        internal ValueTask<StoredGraphRelationship> CreateRelationshipAsync(StoredGraphRelationship relationship, Guid typeId,
            TransactionContext context, CancellationToken cancellationToken = default)
            => store.CreateRelationshipAsync(relationship, typeId, context, cancellationToken, null);

        internal ValueTask<StoredGraphNode?> UpdateNodeAsync(ulong id, IReadOnlyList<string> labels,
            IReadOnlyDictionary<string, object?> properties, IReadOnlyDictionary<string, Guid> labelIds,
            TransactionContext context, CancellationToken cancellationToken = default)
            => store.UpdateNodeAsync(id, labels, properties, labelIds, context, cancellationToken, null, null);

        internal ValueTask<StoredGraphRelationship?> UpdateRelationshipAsync(ulong id, IReadOnlyDictionary<string, object?> properties,
            TransactionContext context, CancellationToken cancellationToken = default)
            => store.UpdateRelationshipAsync(id, properties, context, cancellationToken, null, null);

        internal ValueTask DeleteNodeAsync(ulong id, bool detach, TransactionContext context, CancellationToken cancellationToken = default)
            => store.DeleteNodeAsync(id, detach, context, cancellationToken, null, null);

        internal ValueTask DeleteRelationshipAsync(ulong id, TransactionContext context, CancellationToken cancellationToken = default)
            => store.DeleteRelationshipAsync(id, context, cancellationToken, null, null);
    }
}

internal readonly record struct StoredGraphIndex(string Label, string PropertyKey, bool IsText = false);
