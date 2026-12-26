using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    private const ulong labelsId = GraphLockNamespaces.Labels;
    private readonly Dictionary<string, HashSet<Guid>> _labelTokens = new(StringComparer.Ordinal);
    private long _nodeRecordsDecoded;
    private long _labelEntriesVisited;
    internal long NodeRecordsDecoded => Interlocked.Read(ref _nodeRecordsDecoded);
    internal long LabelEntriesVisited => Interlocked.Read(ref _labelEntriesVisited);
    internal Action? OnLabelEntryRead { get; set; }
    internal Action? OnLabelIndexChanged { get; set; }

    // The live postings of a label. The number affects plan cost only: snapshot visibility and
    // the full predicate remain authoritative.
    internal long EstimateLabelCount(string label)
    {
        lock (_sync) { return _labelTokens.TryGetValue(label, out var tokens) ? _labelPostings.Sum(tokens) : 0; }
    }

    private static Guid[] ResolveLabelIds(IReadOnlyList<string> labels, IReadOnlyDictionary<string, Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var result = new Guid[labels.Count];
        for (int i = 0; i < labels.Count; i++)
        {
            if (!ids.TryGetValue(labels[i], out result[i]) || result[i] == Guid.Empty)
            { throw new ArgumentException(ErrorMessages.LabelIdInvalid, nameof(ids)); }
        }
        return result;
    }

    // Called under directory _sync, after publication or while reconstructing on open.
    private void RememberLabels(GraphRecord record)
    {
        if (record.Node is not { } node) { return; }
        for (int i = 0; i < node.Labels.Count; i++)
        {
            string label = node.Labels[i];
            if (!_labelTokens.TryGetValue(label, out var tokens)) { _labelTokens.Add(label, tokens = []); }
            tokens.Add(record.LabelIds![i]);
        }
    }

    private GraphRecord DecodeRead(ReadOnlyMemory<byte> bytes, PageId page, int slot, string? property)
    {
        var record = GraphRecordCodec.Decode(Expand(bytes, page, slot, property), page, slot);
        if (record.Kind == 1) { Interlocked.Increment(ref _nodeRecordsDecoded); }
        return record;
    }

    private async ValueTask EnsureLabelsAsync(TransactionContext context, CancellationToken token)
    {
        if (!_indexes.TryGetIndex(labelsId, treeName, out _))
        { await _indexes.CreateIndexAsync(context, labelsId, new IndexDefinition(treeName), token).ConfigureAwait(false); }
    }

    private async ValueTask InsertLabelsAsync(GraphRecord record, ulong location, TransactionContext context, CancellationToken token)
    {
        foreach (Guid label in record.LabelIds!)
        {
            await InsertIndexAsync(labelsId, PostingKey(label, record.Id), location, context, token).ConfigureAwait(false);
            _labelPostings.Add(label, 1);
            OnLabelIndexChanged?.Invoke();
            token.ThrowIfCancellationRequested();
        }
    }

    private async ValueTask DeleteLabelsAsync(GraphRecord record, ulong location, TransactionContext context, CancellationToken token)
    {
        foreach (Guid label in record.LabelIds!)
        {
            await DeleteIndexEntryAsync(labelsId, PostingKey(label, record.Id), location, context, token).ConfigureAwait(false);
            _labelPostings.Add(label, -1);
            OnLabelIndexChanged?.Invoke();
            token.ThrowIfCancellationRequested();
        }
    }

    // Sorted union of label ranges, decoding a visible identity once even when it has several
    // selected labels. Conjunctions instead anchor on the cheapest required label and retain
    // the complete expression as a residual, so a common label adds no range work.
    internal IReadOnlyList<StoredGraphNode> ScanLabels(IReadOnlyList<string> labels, TransactionSnapshot snapshot, CancellationToken token)
        => StreamLabels(labels, snapshot, token).ToArray();

    internal IEnumerable<StoredGraphNode> StreamLabels(IReadOnlyList<string> labels, TransactionSnapshot snapshot,
        CancellationToken token, Action? visit = null, Action<long>? reserve = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        token.ThrowIfCancellationRequested();
        Guid[] tokens;
        lock (_sync)
        {
            tokens = labels.SelectMany(label => _labelTokens.TryGetValue(label, out var found) ? found : [])
                .Distinct().ToArray();
        }
        // Lock order is established in EnterMutationAsync. Release directory _sync before any
        // tree latch; readers acquire only tree -> page latches, never the writer/apply gates.
        if (tokens.Length == 0) { yield break; }
        using var postings = new PostingUnion(this, labelsId, tokens, snapshot, visit, reserve, token);
        ulong? returned = null;
        while (postings.MoveNext(out ulong id))
        {
            if (returned == id) { continue; }
            var found = ReadAt(postings.Location, snapshot);
            if (found?.Record.Node is not { } node || node.Id != id ||
                !found.Value.Record.LabelIds!.Contains(postings.Token) ||
                !node.Labels.Any(label => labels.Contains(label, StringComparer.Ordinal))) { continue; }
            returned = id;
            yield return node;
        }
    }

    // The nodes of an index build in the same order. The build reads the property it indexes
    // itself, so this pass leaves the chains of large values alone.
    private IEnumerable<ulong> StreamLabelIds(IReadOnlyList<string> labels, TransactionSnapshot snapshot,
        CancellationToken token, Action? visit, Action<long>? reserve)
    {
        token.ThrowIfCancellationRequested();
        Guid[] tokens;
        lock (_sync)
        {
            tokens = labels.SelectMany(label => _labelTokens.TryGetValue(label, out var found) ? found : [])
                .Distinct().ToArray();
        }
        if (tokens.Length == 0) { yield break; }
        using var postings = new PostingUnion(this, labelsId, tokens, snapshot, visit, reserve, token);
        ulong returned = 0;
        while (postings.MoveNext(out ulong id))
        {
            if (returned == id || ReadAt(postings.Location, snapshot, property: "") is not { Record: var record } ||
                record.Node is not { } node || node.Id != id || !record.LabelIds!.Contains(postings.Token) ||
                !node.Labels.Any(label => labels.Contains(label, StringComparer.Ordinal))) { continue; }
            returned = id;
            yield return id;
        }
    }
}
