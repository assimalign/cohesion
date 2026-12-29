using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentCatalog
{
    // The chunks of a build do not wait for the disk one by one. The build waits when this much of
    // the journal is open, and the commit of the transaction confirms the rest.
    internal long PendingBuildByteLimit { get; set; } = 16L * 1024 * 1024;

    // Reads the visible documents in the order of their ids and inserts their keys in sorted runs, so
    // consecutive entries meet in one leaf whatever order the keys have. Returns the first key that a
    // UNIQUE index refuses, and the memory that a cursor over the built tree takes.
    private async ValueTask<(ExceptionDispatchInfo? InvalidKey, long CursorBytes)> InsertIndexEntriesAsync(
        DocumentIndexMetadata metadata, BTreeIndex index, IndexBuildBudget memory, TransactionContext context,
        CancellationToken cancellationToken)
    {
        ExceptionDispatchInfo? invalidKey = null;
        int applied = 0;
        // At most 63 results precede the final leaf. Count the longest keys
        // for that prefix, including repeats, and cap the tail by a page.
        PriorityQueue<int, int>? cursorKeyLengths = null;
        long cursorKeyBytes = 0;
        long totalKeyBytes = 0;
        int keyCount = 0;
        int longestKey = 0;
        if (metadata.IsUnique)
        {
            memory.Charge(640L);
            cursorKeyLengths = new PriorityQueue<int, int>(64);
        }
        using (var run = new IndexEntryRun(memory.Limit, memory.Fits, memory.Charge, memory.Release))
        {
            foreach (var (document, version) in EnumerateDocuments(metadata.CollectionId, context.Snapshot, cancellationToken: cancellationToken))
            {
                HashSet<IndexKey> keys;
                IndexBuildBudget.Reservation extraction;
                try { (keys, extraction) = Extract(document); }
                catch (DocumentCatalogException refusal) when (refusal.Code == "CD05018" && run.HoldsMemory)
                {
                    // A large document may need the memory of the run. None of its keys is in the run yet.
                    await InsertRunAsync(run).ConfigureAwait(false);
                    run.Dispose();
                    (keys, extraction) = Extract(document);
                }
                using (extraction)
                {
                    foreach (var key in keys)
                    {
                        if (!run.TryAdd(key, version.Location, version.Writer, TransactionSequence.None, default))
                        {
                            await InsertRunAsync(run).ConfigureAwait(false);
                            run.TryAdd(key, version.Location, version.Writer, TransactionSequence.None, default);
                        }
                        CountCursorKey(key.Length);
                    }
                }
            }
            await InsertRunAsync(run).ConfigureAwait(false);
        }

        // One extra leaf can back the previous key across a batch boundary.
        // A leaf holds at most 288 entries (28 bytes even with an empty key).
        // Charge one array header per contributing leaf, at most 64 per batch.
        long retainedKeyBytes = Math.Min(totalKeyBytes, Math.Min(40 * 1024, cursorKeyBytes + 8192) + 8192);
        // When another leaf extends the batch the descriptor array can double from 63.
        long descriptors = Math.Max(keyCount, Math.Min(126, 2 * keyCount)) * 24L;
        long arrays = Math.Min(keyCount, 65) * 32L;
        return (invalidKey, 320L + descriptors + retainedKeyBytes + arrays + 2L * (32L + longestKey));

        (HashSet<IndexKey> Keys, IndexBuildBudget.Reservation Extraction) Extract(DocumentCatalogEntry document)
        {
            var extraction = memory.Reserve();
            try
            {
                extraction.Charge(128L + document.Name.Length * 2L);
                HashSet<IndexKey> keys;
                try { keys = KeysFor(document, metadata, cancellationToken, extraction.Charge); }
                catch (Exception error) when (metadata.IsUnique && error is
                    DocumentConstraintViolationException { Path: not null } or DocumentCatalogException { Code: "CD02026" })
                {
                    // Keep the first key refusal in scan order. The remaining valid
                    // entries can still prove a duplicate before publication.
                    invalidKey ??= ExceptionDispatchInfo.Capture(error);
                    return ([], extraction);
                }
                IndexBuildStateCaptured?.Invoke("keys", keys, extraction.Bytes);
                IndexBuildPostingsBuffered?.Invoke(keys.Count);
                return (keys, extraction);
            }
            catch
            {
                extraction.Dispose();
                throw;
            }
        }

        async ValueTask InsertRunAsync(IndexEntryRun run)
        {
            run.Sort();
            for (int start = 0; start < run.Count; start += IndexBuildLoop.ChunkSize)
            {
                int first = start;
                int end = Math.Min(start + IndexBuildLoop.ChunkSize, run.Count);
                cancellationToken.ThrowIfCancellationRequested();
                AfterIndexRetirementMutation?.Invoke("build-chunk-start");
                await ApplyIndexBuildAsync(context, async bracket =>
                {
                    for (int position = first; position < end; position++)
                    {
                        await run.InsertAsync(index, bracket, position, cancellationToken).ConfigureAwait(false);
                        AfterIndexPostingApplied?.Invoke(++applied);
                    }
                    return true;
                }, cancellationToken, durable: false).ConfigureAwait(false);
                _storage.ConfirmPendingCommits(PendingBuildByteLimit);
                AfterIndexRetirementMutation?.Invoke("build-chunk");
            }
            run.Clear();
        }

        void CountCursorKey(int length)
        {
            if (cursorKeyLengths is null) { return; }
            longestKey = Math.Max(longestKey, length);
            totalKeyBytes += length;
            keyCount = Math.Min(63 + 288, keyCount + 1);
            if (cursorKeyLengths.Count < 64)
            {
                cursorKeyLengths.Enqueue(length, length);
                cursorKeyBytes += length;
            }
            else if (length > cursorKeyLengths.Peek())
            {
                cursorKeyBytes += length - cursorKeyLengths.DequeueEnqueue(length, length);
            }
        }
    }

    // Looks for two documents with one key among neighbors in the built tree.
    private async ValueTask ValidateUniqueIndexAsync(DocumentIndexMetadata metadata, BTreeIndex index, long cursorBytes,
        IndexBuildBudget memory, TransactionContext context, CancellationToken cancellationToken)
    {
        (ulong Previous, ulong Current)? conflict = null;
        using (var cursorGrant = memory.Reserve())
        {
            cursorGrant.Charge(cursorBytes);
            // The completed tree supplies key order. Retain just the previous
            // key, rather than a collection-wide UNIQUE preflight hash set.
            await using var cursor = index.OpenCursor(context.Snapshot, IndexKeyRange.All, cancellationToken: cancellationToken);
            IndexKey? previous = null;
            ulong previousReference = 0;
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = cursor.CurrentKey;
                bool unknown = false;
                for (int component = 0; component < metadata.Keys.Count; component++)
                {
                    int offset = component == 0 ? 0 : DocumentIndexKeys.OrderPrefix(key, component).Length;
                    if (key.Encoded.Span[offset] is 0 or 1)
                    {
                        unknown = true;
                        break;
                    }
                }
                if (!unknown && previous is { } last && last.Equals(key))
                {
                    conflict = (previousReference, cursor.CurrentEntryReference);
                    break;
                }
                previous = unknown ? null : key;
                previousReference = cursor.CurrentEntryReference;
            }
        }
        // The cursor and its grant are released before the duplicate's content is admitted.
        if (conflict is { } pair)
        {
            var holder = IndexDocument(metadata, pair.Previous, context.Snapshot);
            var duplicate = IndexDocument(metadata, pair.Current, context.Snapshot);
            // Restore ordinal scan order for entries tied by physical reference.
            if (string.CompareOrdinal(holder.Id, duplicate.Id) > 0) { (holder, duplicate) = (duplicate, holder); }
            throw Duplicate(metadata, context.Snapshot, holder, duplicate, memory, cancellationToken);
        }
    }
}
