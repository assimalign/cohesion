using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class PostingIndex
{
    internal Action<long>? QueryReadTimedForTest { get; set; }

    internal IndexCorruptionException QueryCorruption()
    {
        IndexEventSource.Log.IndexCorruptionDetected(Storage, Name, Registration.RootPageId, FormatVersion);
        return new IndexCorruptionException(Name, Registration.RootPageId, FormatVersion, FormatVersion,
            ErrorMessages.PostingQueryPayload);
    }

    private bool TryBeginRead(PostingQueryBudget? budget, CancellationToken token, out long started)
    {
        SpinWait backoff = default;
        while (true)
        {
            Latch.EnterRead(token);
            started = QueryReadTimedForTest is null ? 0 : Stopwatch.GetTimestamp();
            if (budget is null || !_queryGuard.RequiresRollback) { return true; }
            // Rollback needs this latch. Yield, then back off to scheduler sleeps between
            // attempts. Charge each retry and let cancellation interrupt the next acquisition.
            EndRead(started);
            if (!budget.Visit()) { return false; }
            backoff.SpinOnce();
        }
    }

    private void EndRead(long started)
    {
        long elapsed = started == 0 ? 0 : Stopwatch.GetTimestamp() - started;
        Latch.ExitRead();
        if (started != 0) { QueryReadTimedForTest?.Invoke(elapsed); }
    }

    /// <summary>
    /// Opens an inclusive reference seek for one term at a pinned snapshot. Opening visits no pages.
    /// </summary>
    /// <param name="snapshot">The reader's visibility snapshot.</param>
    /// <param name="term">The exact dictionary key.</param>
    /// <param name="startReference">The first eligible reference, inclusive.</param>
    /// <returns>A forward cursor with bounded batch storage.</returns>
    /// <exception cref="IndexException">The term is empty or exceeds the dictionary limit.</exception>
    public PostingCursor OpenCursor(TransactionSnapshot snapshot, IndexKey term, ulong startReference = 0)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateTerm(term);
        return new PostingCursor(this, snapshot, term, startReference);
    }

    internal int ReadBatch(IndexKey term, TransactionSnapshot snapshot, ref PostingPosition next,
        PostingRecord[] buffer, byte[] payloads, out bool done, CancellationToken token, PostingQueryBudget? budget = null,
        PostingTree.LeafContinuation? continuation = null)
    {
        if (!TryBeginRead(budget, token, out long started)) { done = false; return 0; }
        try
        {
            return _tree.CopyBatch(_dictionary.ReadDictionaryValue(term), snapshot, ref next, buffer, payloads, out done, continuation);
        }
        finally { EndRead(started); }
    }

    internal bool TryGetQueryDocumentLength(TransactionSnapshot snapshot, ulong reference,
        PostingQueryBudget budget, CancellationToken token, out int length)
    {
        length = 0;
        var next = new PostingPosition(reference, 0);
        while (budget.Visit())
        {
            if (!TryBeginRead(budget, token, out long started)) { return false; }
            try
            {
                int? hit = _tree.ReadDocumentLength(_dictionary.ReadDictionaryValue(default), snapshot, ref next, out bool done);
                if (hit.HasValue) { length = hit.Value; return true; }
                if (done) { throw QueryCorruption(); }
            }
            finally { EndRead(started); }
        }
        return false;
    }

    internal long GetQueryPostingCount(IndexKey term, PostingQueryBudget budget, CancellationToken token)
    {
        if (!TryBeginRead(budget, token, out long started)) { return 0; }
        try { return _tree.GetCount(_dictionary.ReadDictionaryValue(term)); }
        finally { EndRead(started); }
    }

    /// <summary>
    /// Reads the document length from the version visible at a pinned snapshot, including documents without terms.
    /// </summary>
    /// <param name="snapshot">The pinned statement snapshot.</param>
    /// <param name="entryReference">The document reference.</param>
    /// <returns>The length, or null when the document is absent from this snapshot.</returns>
    /// <exception cref="ArgumentNullException">The snapshot is null.</exception>
    public int? GetDocumentLength(TransactionSnapshot snapshot, ulong entryReference)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var next = new PostingPosition(entryReference, 0);
        while (true)
        {
            Latch.EnterRead();
            try
            {
                var documentState = _dictionary.ReadDictionaryValue(default);
                int? length = _tree.ReadDocumentLength(documentState, snapshot, ref next, out bool done);
                if (done) { return length; }
            }
            finally { Latch.ExitRead(); }
        }
    }

    /// <summary>
    /// Reads physical term frequency, document count and total document length under one read latch.
    /// </summary>
    /// <param name="term">The dictionary term, which may be absent.</param>
    /// <returns>Physical counters, including unpruned document and posting versions.</returns>
    /// <exception cref="IndexException">The term is outside the supported limits.</exception>
    public PostingCounters GetCounters(IndexKey term)
    {
        ValidateTerm(term);
        Latch.EnterRead();
        try
        {
            long count = _tree.GetCount(_dictionary.ReadDictionaryValue(term));
            using var metadata = Storage.PageManager.GetPage((PageId)Registration.RootPageId);
            var body = MetadataBody(metadata);
            return new(count, BinaryPrimitives.ReadInt64LittleEndian(body[16..]), BinaryPrimitives.ReadInt64LittleEndian(body[24..]));
        }
        finally { Latch.ExitRead(); }
    }

    /// <summary>
    /// Enumerates physically populated dictionary terms in byte order. Each move seeks by a copied key.
    /// </summary>
    /// <param name="range">Inclusive or exclusive bounds in unsigned byte order.</param>
    /// <param name="includeEmpty">Whether to return terms that have no posting any more, so that a caller can count the work.</param>
    /// <param name="cancellationToken">Cancels between dictionary entries or during latch acquisition.</param>
    /// <returns>Owned dictionary keys. An iterator observes concurrent physical changes ahead of its position.</returns>
    public IEnumerable<IndexKey> EnumerateTerms(IndexKeyRange range, bool includeEmpty = false, CancellationToken cancellationToken = default)
    {
        var start = new IndexKey(range.Start.GetValueOrDefault().Encoded.ToArray());
        IndexKey? end = range.End is { } upper ? new IndexKey(upper.Encoded.ToArray()) : null;
        return WalkTerms(start, range.Start.HasValue && range.IsStartInclusive, end, range.IsEndInclusive, includeEmpty, cancellationToken);
    }

    private IEnumerable<IndexKey> WalkTerms(IndexKey start, bool inclusive, IndexKey? end, bool includeEnd, bool includeEmpty, CancellationToken token)
    {
        while (true)
        {
            if (!TryGetNextDictionaryTerm(start, inclusive, end, includeEnd, out start, out long count, token)) { yield break; }
            inclusive = false;
            // The caller can access the underlying memory of an IndexKey. Keep the continuation private.
            if (count > 0 || includeEmpty && start.Length != 0) { yield return new IndexKey(start.Encoded.ToArray()); }
        }
    }

    // Includes physically empty terms. A prefix scan charges each seek, even when no posting survives.
    internal bool TryGetNextDictionaryTerm(IndexKey start, bool inclusive, IndexKey? end, bool includeEnd,
        out IndexKey term, out long count, CancellationToken token, PostingQueryBudget? budget = null)
    {
        if (!TryBeginRead(budget, token, out long started)) { term = default; count = 0; return false; }
        try
        {
            count = 0;
            if (!_dictionary.TryGetDictionaryKey(start, inclusive, out term)) { return false; }
            int comparison = end.HasValue ? term.CompareTo(end.Value) : -1;
            if (comparison > 0 || (comparison == 0 && !includeEnd)) { return false; }
            if (term.Length != 0) { count = _tree.GetCount(_dictionary.ReadDictionaryValue(term)); }
            return true;
        }
        finally { EndRead(started); }
    }
}
