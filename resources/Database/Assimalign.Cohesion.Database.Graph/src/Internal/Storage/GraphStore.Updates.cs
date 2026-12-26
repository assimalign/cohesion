using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    // The caller supplies the full label set, catalog ids and property map.
    // A concurrent change since the snapshot aborts either update.
    // GQL filters pure no-ops first. Each storage update publishes a new MVCC version
    // even if the values are identical. An absent identity returns null.
    internal async ValueTask<StoredGraphNode?> UpdateNodeAsync(ulong id, IReadOnlyList<string> labels,
        IReadOnlyDictionary<string, object?> properties, IReadOnlyDictionary<string, Guid> labelIds,
        TransactionContext context, CancellationToken cancellationToken, Action<int>? visit, Action<long>? reserve)
    {
        ArgumentNullException.ThrowIfNull(labelIds);
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(properties);
        foreach (string label in labels) { ArgumentException.ThrowIfNullOrWhiteSpace(label); }
        using var mutation = await EnterMutationAsync(context, cancellationToken).ConfigureAwait(false);
        context = mutation.RefreshSnapshot(context);
        EnsureUnchanged(1, id, context);
        if (Find(1, id, context.Snapshot) is not { } prior) { return null; }
        var record = new GraphRecord(1, id, new StoredGraphNode(id,
            labels.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), properties), Revision: checked(prior.Record.Revision + 1));
        record = record with { LabelIds = ResolveLabelIds(record.Node!.Value.Labels, labelIds) };
        byte[] bytes = await EncodeAsync(record, context.Sequence).ConfigureAwait(false);
        record = GraphRecordCodec.Decode(bytes, names: _names);
        var node = record.Node!.Value;
        var old = prior.Record.Node!.Value;
        var definitions = MutationDefinitions(context);
        // Validate every new key before tombstoning either the record or an index entry.
        var changes = HasTextIndexes ? TextChanges(definitions, node, cancellationToken, reserve, visit)
            : definitions.Where(index => node.Labels.Contains(index.Label!, StringComparer.Ordinal)
                && node.Properties.ContainsKey(index.PropertyKey!))
                .Select(index => (index.Id, Key: Composite(GraphRecordCodec.Key(node.Properties[index.PropertyKey!]), id))).ToArray();
        bool published = false;
        ulong inserted = await ApplyAsync(context, async bracket =>
        {
            var location = Insert(bracket, bytes, context, prior.Reference);
            await DeleteLocationAsync(prior.Record, prior.Reference.Location, context, cancellationToken).ConfigureAwait(false);
            await InsertLocationAsync(record, location, context, cancellationToken).ConfigureAwait(false);
            await DeleteLabelsAsync(prior.Record, prior.Reference.Location, context, cancellationToken).ConfigureAwait(false);
            await InsertLabelsAsync(record, location, context, cancellationToken).ConfigureAwait(false);
            foreach (var definition in definitions)
            {
                if (old.Labels.Contains(definition.Label!, StringComparer.Ordinal) && old.Properties.TryGetValue(definition.PropertyKey!, out var value))
                {
                    foreach (var key in PropertyKeys(definition, value, id, cancellationToken, reserve, visit))
                    { await DeleteIndexEntryAsync(definition.Id, key, prior.Reference.Location, context, cancellationToken).ConfigureAwait(false); }
                }
            }
            foreach (var change in changes)
            { await InsertIndexAsync(change.Id, change.Key, location, context, cancellationToken).ConfigureAwait(false); }
            await ChangeSearchIndexesAsync(prior.Record, prior.Reference.Location, false, context, cancellationToken, visit, reserve).ConfigureAwait(false);
            await ChangeSearchIndexesAsync(record, location, true, context, cancellationToken, visit, reserve).ConfigureAwait(false);
            Tombstone(bracket, prior.Reference, context, location);
            SaveRegistrations(bracket);
            published = PublishMarked(record, location, context.Sequence);
            return location;
        }, cancellationToken).ConfigureAwait(false);
        if (!published) { Add(record, inserted, context.Sequence); }
        return node;
    }

    // The new version keeps its identity, endpoints and type, including for a no-op update.
    internal async ValueTask<StoredGraphRelationship?> UpdateRelationshipAsync(ulong id,
        IReadOnlyDictionary<string, object?> properties, TransactionContext context, CancellationToken cancellationToken,
        Action<int>? visit, Action<long>? reserve)
    {
        ArgumentNullException.ThrowIfNull(properties);
        using var mutation = await EnterMutationAsync(context, cancellationToken).ConfigureAwait(false);
        context = mutation.RefreshSnapshot(context);
        EnsureUnchanged(2, id, context);
        if (Find(2, id, context.Snapshot) is not { } prior) { return null; }
        var old = prior.Record.Relationship!.Value;
        var record = new GraphRecord(2, id, Relationship: new StoredGraphRelationship(id, old.SourceId, old.TargetId, old.Type, properties),
            Revision: checked(prior.Record.Revision + 1), TypeId: prior.Record.TypeId);
        byte[] bytes = await EncodeAsync(record, context.Sequence).ConfigureAwait(false);
        record = GraphRecordCodec.Decode(bytes, names: _names);
        bool published = false;
        ulong inserted = await ApplyAsync(context, async bracket =>
        {
            var location = Insert(bracket, bytes, context, prior.Reference);
            await RemoveRelationshipAsync(prior, bracket, context, cancellationToken, visit, reserve, location).ConfigureAwait(false);
            await InsertLocationAsync(record, location, context, cancellationToken).ConfigureAwait(false);
            await InsertAdjacencyAsync(record, location, context, cancellationToken).ConfigureAwait(false);
            await InsertRelationshipTypeAsync(record, location, context, cancellationToken).ConfigureAwait(false);
            await ChangeSearchIndexesAsync(record, location, true, context, cancellationToken, visit, reserve).ConfigureAwait(false);
            SaveRegistrations(bracket);
            published = PublishMarked(record, location, context.Sequence);
            return location;
        }, cancellationToken).ConfigureAwait(false);
        if (!published) { Add(record, inserted, context.Sequence); }
        return record.Relationship;
    }

}
