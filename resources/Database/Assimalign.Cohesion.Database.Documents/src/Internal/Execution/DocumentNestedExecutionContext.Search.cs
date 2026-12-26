using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions.Internal;
using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentNestedExecutionContext
{
    // Statement-local and keyed by syntax identity. Neither a repeated subquery
    // nor a second alias of the same collection can overwrite another score.
    private Dictionary<OqlCallExpression, SearchHits[]>? _searches;

    private sealed record SearchHits(DocumentSearchInput Input, Dictionary<string, (DocumentCatalogEntry Document, float Rank)> Rows,
        List<DocumentCatalogEntry>? Ranked);

    internal object? SearchValue(OqlCallExpression call, DocumentEvaluationContext document)
    {
        if (_searches is null || !_searches.TryGetValue(call, out var sources))
        {
            throw call.Name == "SEARCH"
                ? new DocumentPlanningException("CD01059", ErrorMessages.SearchReceiver, call.Location)
                : new DocumentPlanningException("CD01060", ErrorMessages.SearchScoreReceiver, call.Location);
        }
        float? best = null;
        foreach (var hits in sources)
        {
            string? id = document.Id;
            if (hits.Input.Joined)
            {
                id = null;
                for (var binding = document.Bindings; binding is not null; binding = binding.Parent)
                {
                    if (binding.Name != hits.Input.Alias) { continue; }
                    if (binding.Value is DocumentEvaluationContext joined) { id = joined.Id; }
                    break;
                }
            }
            if (id is not null && hits.Rows.TryGetValue(id, out var match))
            { best = Math.Max(best ?? 0, match.Rank); }
        }
        if (call.Name == "SEARCH") { return best.HasValue; }
        return best.HasValue ? ApproximateNumber.ToDecimal(best.Value) : null;
    }

    // Null when no search restricts the documents and the collection is read.
    internal async ValueTask<IReadOnlyList<DocumentCatalogEntry>?> SearchAsync(DocumentSearchPath path, CancellationToken token)
    {
        _searches ??= new(ReferenceEqualityComparer.Instance);
        if (!_searches.ContainsKey(path.Inputs[0].Predicate))
        {
            // The statement can go on without a select that found no room, so a search is kept with all of
            // its inputs or not at all.
            long kept = _retained.Bytes;
            var inputs = new List<SearchHits>(path.Inputs.Count);
            try
            {
                _retained.Charge(path.QueryBytes);
                foreach (var input in path.Inputs)
                {
                    bool ranked = path.Scores.Values.Contains(input.Alias);
                    var hits = new SearchHits(input, new(StringComparer.Ordinal), path.RankOrdered ? [] : null);
                    try { await LoadAsync(hits, ranked, path.TopK, input.Joined ? null : path.IdentityRange, token).ConfigureAwait(false); }
                    catch (IndexException error) when (error is not (IndexCorruptionException or IndexFormatException))
                    { throw new DocumentPlanningException("CD02030", ErrorMessages.SearchLimit, input.Predicate.Arguments[1].Location, error); }
                    inputs.Add(hits);
                }
            }
            catch
            {
                _retained.Rewind(kept);
                throw;
            }
            foreach (var hits in inputs) { _searches.Add(hits.Input.Predicate, [hits]); }
            foreach (var score in path.Scores) { _searches.Add(score.Key, inputs.Where(hits => hits.Input.Alias == score.Value).ToArray()); }
        }

        // Only a mandatory conjunct can restrict the input universe. The full
        // expression is evaluated again, including OR, NOT and joined aliases.
        var seed = path.Inputs.Where(i => i.Mandatory).Select(i => _searches[i.Predicate][0]).MinBy(hit => hit.Rows.Count);
        if (seed is null) { return null; }
        if (seed.Ranked is not null) { return seed.Ranked; }
        return seed.Rows.Values.Select(hit => hit.Document).ToArray();
    }

    private async ValueTask LoadAsync(SearchHits hits, bool ranked, int? topK, RecordNameRange? ids, CancellationToken token)
    {
        var input = hits.Input;
        var snapshot = _operation.Context.Snapshot;
        var memory = _operation.GetStatementMemory(token);
        var index = _database.Catalog.ResolvePostings(input.Index);
        long available = memory.Remaining;
        if (available <= 0) { throw Exhausted(); }

        // The rank API reserves a heap of capacity k up front. Without a page
        // bound, count exact visible hits first so a selective query never pays
        // for a heap sized to the whole collection or its retained history.
        int count = 0;
        if (!ranked || topK is null)
        {
            using var workspace = memory.Reserve();
            long limit = ranked ? available : Math.Max(1, available / 2);
            workspace.Charge(limit);
            await using var scan = index.OpenScan(snapshot, input.Query, int.MaxValue, limit, cancellationToken: token);
            while (await scan.MoveNextAsync(token).ConfigureAwait(false))
            {
                if (ranked) { count++; }
                else { Add(scan.CurrentEntryReference, 0); }
            }
            if (scan.StoppedAtBound) { throw Exhausted(); }
        }
        if (!ranked) { return; }
        PostingMatch[] matches;
        using (var workspace = memory.Reserve())
        {
            workspace.Charge(available);
            var result = index.FindTopK(snapshot, input.Query, topK ?? count, int.MaxValue, available, cancellationToken: token);
            if (result.StoppedAtBound) { throw Exhausted(); }
            matches = result.Matches;
        }
        using var results = memory.Reserve();
        results.Charge(24L + matches.Length * 16L);
        foreach (var match in matches) { Add(match.EntryReference, match.Rank); }

        void Add(ulong reference, float rank)
        {
            token.ThrowIfCancellationRequested();
            if (_database.Catalog.PostingDocument(input.Index.CollectionId, reference, snapshot) is not { } document ||
                ids?.Contains(document.Id) == false) { return; }
            _retained.Charge(320L + document.Id.Length * 2L + (hits.Ranked is null ? 0 : 192L));
            hits.Rows.Add(document.Id, (document, rank));
            hits.Ranked?.Add(document);
        }

        DocumentPlanningException Exhausted() => new("CD05018", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.AggregateMemoryExceeded, _database.Engine.EngineOptions.StatementMemoryBudget), input.Predicate.Location);
    }
}
