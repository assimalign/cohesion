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
    private const ulong relationshipTypesId = GraphLockNamespaces.RelationshipTypes;
    private readonly Dictionary<string, HashSet<Guid>> _relationshipTypeTokens = new(StringComparer.Ordinal);
    private long _relationshipTypeEntriesVisited;
    internal long RelationshipTypeEntriesVisited => Interlocked.Read(ref _relationshipTypeEntriesVisited);
    internal Action? OnRelationshipTypeEntryRead { get; set; }
    internal Action? OnRelationshipTypeIndexChanged { get; set; }

    // Retain every catalog identity seen for a name, including historical versions. The
    // directory selects ranges only; posting and record visibility decide the result.
    private void RememberRelationshipType(GraphRecord record)
    {
        if (record.Relationship is not { } relationship) { return; }
        if (!_relationshipTypeTokens.TryGetValue(relationship.Type, out var tokens))
        { _relationshipTypeTokens.Add(relationship.Type, tokens = []); }
        tokens.Add(record.TypeId);
    }

    private async ValueTask EnsureRelationshipTypesAsync(TransactionContext context, CancellationToken token)
    {
        if (!_indexes.TryGetIndex(relationshipTypesId, treeName, out _))
        { await _indexes.CreateIndexAsync(context, relationshipTypesId, new IndexDefinition(treeName), token).ConfigureAwait(false); }
    }

    private async ValueTask InsertRelationshipTypeAsync(GraphRecord record, ulong location, TransactionContext context, CancellationToken token)
    {
        await InsertIndexAsync(relationshipTypesId, PostingKey(record.TypeId, record.Id), location, context, token).ConfigureAwait(false);
        _relationshipTypePostings.Add(record.TypeId, 1);
        OnRelationshipTypeIndexChanged?.Invoke();
        token.ThrowIfCancellationRequested();
    }

    private async ValueTask DeleteRelationshipTypeAsync(GraphRecord record, ulong location, TransactionContext context, CancellationToken token)
    {
        await DeleteIndexEntryAsync(relationshipTypesId, PostingKey(record.TypeId, record.Id), location, context, token).ConfigureAwait(false);
        _relationshipTypePostings.Add(record.TypeId, -1);
        OnRelationshipTypeIndexChanged?.Invoke();
        token.ThrowIfCancellationRequested();
    }

    // Merge selected name/token ranges in identity order. A self-loop has exactly one type
    // posting; historical versions and recreated names cannot duplicate a visible identity.
    internal IEnumerable<StoredGraphRelationship> StreamRelationshipTypes(IReadOnlyList<string> types, TransactionSnapshot snapshot,
        CancellationToken token, Action? visit = null, Action<long>? reserve = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        token.ThrowIfCancellationRequested();
        Guid[] tokens;
        lock (_sync)
        {
            tokens = types.SelectMany(type => _relationshipTypeTokens.TryGetValue(type, out var found) ? found : [])
                .Distinct().ToArray();
        }
        // Lock order is established in EnterMutationAsync. Release directory _sync before any
        // tree latch; readers acquire only tree -> page latches, never the writer/apply gates.
        if (tokens.Length == 0) { yield break; }
        using var postings = new PostingUnion(this, relationshipTypesId, tokens, snapshot, visit, reserve, token);
        ulong? returned = null;
        while (postings.MoveNext(out ulong id))
        {
            if (returned == id) { continue; }
            var found = ReadAt(postings.Location, snapshot);
            if (found?.Record.Relationship is not { } relationship || relationship.Id != id ||
                found.Value.Record.TypeId != postings.Token ||
                !types.Contains(relationship.Type, StringComparer.Ordinal)) { continue; }
            returned = id;
            yield return relationship;
        }
    }
}
