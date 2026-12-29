using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class PostingIndex
{
    internal const int BulkFillPercent = 90;
    private const int confirmationBytes = 16 * 1024 * 1024;

    // Only a freshly created handle can start a build. Attach opens a catalog registration.
    private bool _bulkBuildAvailable;

    /// <summary>
    /// Loads sorted document lengths and postings into a newly created, unpublished index.
    /// Advancing the returned enumerator processes at most 64 input records in one storage transaction.
    /// </summary>
    /// <param name="snapshot">The pinned build snapshot. Its nonzero owner stamps every document and posting.</param>
    /// <param name="documents">Every indexed reference, including documents without terms, in strictly increasing
    /// unsigned order. Each length is nonnegative and uses the same units as ordinary document insertion.</param>
    /// <param name="postings">The postings of those documents, in ascending unsigned term-byte order and then
    /// strictly increasing unsigned reference order within each term. The caller supplies at most
    /// <see cref="MaxTerms"/> distinct terms per document. Payload bytes use the caller's encoding.</param>
    /// <param name="reserveMemory">Grants bytes beyond the fixed workspace of a build, or returns false. The
    /// build asks for 4 KiB at a time, about 16 bytes for each page of documents, to keep the references of
    /// <paramref name="documents"/>. Without them it looks the document of each posting up in the pages it has
    /// written, which is several times slower for references with gaps. The bytes are in use until the build ends.</param>
    /// <param name="cancellationToken">Cancels enumeration, batch processing or final installation.</param>
    /// <returns>A sequence of committed batch sizes that can be enumerated once. The caller can checkpoint
    /// after each yielded batch. Advance until the enumerator returns false to install the completed index.</returns>
    /// <remarks>
    /// Calling this method validates its arguments. Build work starts on the first
    /// <c>MoveNext</c>, which checks that the index is empty and the handle has never started a build,
    /// then reserves the handle.
    /// Until then, both input streams and the index are untouched, and the handle remains available
    /// for another build.
    /// The caller must reserve the owner with its abandonment intent before any build page can
    /// become durable, commit index creation, and retain exclusive DDL ownership throughout enumeration.
    /// A yielded batch and the final installation are committed but can still be awaiting durability.
    /// After each bracket, the build waits if at least 16 MiB of the storage's journal
    /// still needs a durable flush, including records appended before the build began.
    /// The caller must make a waiting commit on this storage to cover the remaining records before
    /// making the index visible. If enumeration stops early, is cancelled or
    /// fails, dispose the enumerator and retain the abandonment intent so retirement reclaims the owner's
    /// staged pages and roots. Publish the catalog registration and clear the intent only after successful exhaustion.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The snapshot or either input sequence is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The snapshot has no writer.</exception>
    /// <exception cref="IndexException">A reference, length, key, payload or input order is invalid (CK06108),
    /// or the index is populated, reattached or already used for a bulk build (CK06109).</exception>
    /// <exception cref="StorageOfflineException">The storage is offline or a journal confirmation failed.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public IEnumerable<int> BulkBuild(TransactionSnapshot snapshot,
        IEnumerable<(ulong EntryReference, int DocumentLength)> documents,
        IEnumerable<(IndexKey Term, ulong EntryReference, ReadOnlyMemory<byte> Payload)> postings,
        Func<long, bool>? reserveMemory = null, CancellationToken cancellationToken = default)
        => BulkBuild(snapshot, documents, postings, confirmationBytes, reserveMemory, cancellationToken);

    // The crash tests exercise the same confirmation path at a smaller byte limit.
    internal IEnumerable<int> BulkBuild(TransactionSnapshot snapshot,
        IEnumerable<(ulong EntryReference, int DocumentLength)> documents,
        IEnumerable<(IndexKey Term, ulong EntryReference, ReadOnlyMemory<byte> Payload)> postings,
        int byteLimit, Func<long, bool>? reserveMemory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(postings);
        ArgumentOutOfRangeException.ThrowIfZero(snapshot.Owner.Value);
        return BuildBatches(snapshot.Owner.Value, ReadBulkInput(documents, postings, reserveMemory, cancellationToken), byteLimit, cancellationToken);
    }

    private static IEnumerable<BulkEntry> ReadBulkInput(IEnumerable<(ulong EntryReference, int DocumentLength)> documents,
        IEnumerable<(IndexKey Term, ulong EntryReference, ReadOnlyMemory<byte> Payload)> postings,
        Func<long, bool>? reserveMemory, CancellationToken token)
    {
        var references = new PostingReferenceSet(reserveMemory);
        ulong previous = 0;
        bool first = true;
        foreach (var (reference, length) in documents)
        {
            token.ThrowIfCancellationRequested();
            if (length < 0 || (!first && reference <= previous)) { throw new IndexException(ErrorMessages.SortedBuildInput); }
            references.Add(reference);
            yield return new(default, reference, default, length, true);
            previous = reference;
            first = false;
        }

        IndexKey lastTerm = default;
        foreach (var (term, reference, payload) in postings)
        {
            token.ThrowIfCancellationRequested();
            if (term.Length is 0 or > MaxTermLength || payload.Length > MaxPayloadLength)
            { throw new IndexException(ErrorMessages.SortedBuildInput); }
            int order = term.CompareTo(lastTerm);
            if (order < 0 || (order == 0 && reference <= previous))
            { throw new IndexException(ErrorMessages.SortedBuildInput); }
            // The source may reuse its key and payload buffers on the next MoveNext.
            if (order != 0) { lastTerm = new IndexKey(term.Encoded.ToArray()); }
            previous = reference;
            yield return new(lastTerm, reference, payload.ToArray(), 0, references.Contains(reference));
        }
    }

    private IEnumerable<int> BuildBatches(ulong writer, IEnumerable<BulkEntry> source, int byteLimit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Latch.EnterWrite();
        try
        {
            if (!_bulkBuildAvailable) { throw new IndexException(ErrorMessages.SortedBuildTarget); }
            RequireEmptyDictionary();
            _bulkBuildAvailable = false;
        }
        finally { Latch.ExitWrite(); }

        var terms = new PostingTree.BulkWriter(_tree);
        var dictionary = new BTreeBulkWriter(Storage, Latch, Registration.OwnerId);
        var lengthBytes = new byte[sizeof(int)];
        PostingValue markers = default;
        IndexKey activeTerm = default;
        long documents = 0, totalLength = 0;

        void FinishTerm(StorageTransaction bracket)
        {
            if (documents == 0) { return; }
            byte[] state = terms.Finish(bracket);
            if (!dictionary.TryAppend(activeTerm.Encoded.Span, 0, 0, 0, state)) { throw new IndexException(ErrorMessages.SortedBuildInput); }
            dictionary.Write(bracket);
            if (activeTerm.Length == 0) { markers = new PostingValue(Registration.RootPageId, state); }
        }

        // Read, validate and copy caller-owned memory outside the bracket and the latch.
        foreach (var batch in source.Chunk(64))
        {
            using (var bracket = Storage.BeginTransaction())
            {
                Latch.EnterWrite();
                try
                {
                    foreach (var entry in batch)
                    {
                        token.ThrowIfCancellationRequested();
                        var payload = entry.Payload;
                        if (entry.Term.Length == 0)
                        {
                            documents++;
                            totalLength = checked(totalLength + entry.Length);
                            BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, entry.Length);
                            payload = lengthBytes;
                        }
                        else
                        {
                            if (!entry.Term.Equals(activeTerm))
                            {
                                FinishTerm(bracket);
                                activeTerm = entry.Term;
                            }
                            // A reference that the set does not hold uses the same bounded on-page seek as a
                            // subsequent mutation, even before the dictionary is installed.
                            if (!entry.Known && !_tree.TryGetLatest(markers, entry.Reference, out _))
                            { throw new IndexException(ErrorMessages.SortedBuildInput); }
                        }
                        terms.Append(bracket, new PostingRecord(entry.Reference, 0, writer, 0, payload));
                    }
                }
                finally { Latch.ExitWrite(); }
                bracket.Commit(awaitDurability: false);
            }
            Storage.ConfirmPendingCommits(byteLimit);
            yield return batch.Length;
            token.ThrowIfCancellationRequested();
        }

        using (var final = Storage.BeginTransaction())
        {
            Latch.EnterWrite();
            try
            {
                token.ThrowIfCancellationRequested();
                ClaimMetadata(final);
                RequireEmptyDictionary();
                FinishTerm(final);
                dictionary.Finish(final, _dictionary.RootPageId);
                AdjustCounters(final, documents, totalLength);
            }
            finally { Latch.ExitWrite(); }
            final.Commit(awaitDurability: false);
        }
        Storage.ConfirmPendingCommits(byteLimit);
    }

    private void RequireEmptyDictionary()
    {
        // Includes the private document key and retained physical entries whose live count is zero.
        if (_dictionary.TryGetDictionaryKey(default, true, out _))
        { throw new IndexException(ErrorMessages.SortedBuildTarget); }
    }

    // Known says that the entry is a document or that the reference set holds the document of the posting.
    private readonly record struct BulkEntry(IndexKey Term, ulong Reference, ReadOnlyMemory<byte> Payload, int Length, bool Known);
}
