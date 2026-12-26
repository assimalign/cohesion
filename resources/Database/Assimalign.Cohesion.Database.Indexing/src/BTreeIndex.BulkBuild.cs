using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class BTreeIndex
{
    // Eight pages are 64 KiB of journal, small beside any checkpoint size.
    private const int bulkBatchLeaves = 8;
    private const int bulkConfirmationBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Loads live entries in ascending order into a new, empty tree that no reader uses yet.
    /// Each advance of the returned enumerator fills eight leaves and writes them in one storage transaction.
    /// </summary>
    /// <param name="entries">The entries in strictly ascending order of unsigned key bytes, then unsigned entry
    /// reference, then writer. The tree copies a key before it takes the next entry, so the source can reuse
    /// the key's memory.</param>
    /// <param name="cancellationToken">Cancels the build between two entries and before the installation.</param>
    /// <returns>The number of entries each committed batch took, a sequence that can be enumerated once.
    /// The caller can checkpoint after each batch. Advance until the enumerator returns false: that step
    /// installs the tree.</returns>
    /// <remarks>
    /// <para>
    /// The build starts with the first advance. It fills each page to 90 percent, which leaves room for later
    /// inserts. It performs no uniqueness check; the builder owns duplicate detection.
    /// </para>
    /// <para>
    /// The written pages belong to the tree's object, but the tree stays empty until the installation. The caller
    /// commits the creation of the index and keeps every other writer away from it throughout. When the enumeration
    /// fails or stops early, it retires the object, which releases the pages.
    /// </para>
    /// <para>
    /// Batches and installation commit without waiting for the disk. The build waits after a batch when at
    /// least 16 MiB of the storage's journal is not on the disk yet. The caller makes a waiting commit on this
    /// storage before it makes the index visible.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The entries are null.</exception>
    /// <exception cref="IndexException">A key is longer than <see cref="MaxKeyLength"/> or an entry does not come after
    /// the one before it (CK06108), or the tree holds entries (CK06109).</exception>
    /// <exception cref="StorageOfflineException">The storage is offline, or it could not confirm its journal.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public IEnumerable<int> BulkBuild(IEnumerable<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> entries,
        CancellationToken cancellationToken = default)
        => BulkBuild(entries, bulkBatchLeaves, bulkConfirmationBytes, cancellationToken);

    // Tests build trees of several levels in small batches.
    internal IEnumerable<int> BulkBuild(IEnumerable<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> entries,
        int batchLeaves, int byteLimit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return BuildBatches(entries, batchLeaves, byteLimit, cancellationToken);
    }

    private IEnumerable<int> BuildBatches(IEnumerable<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> entries,
        int batchLeaves, int byteLimit, CancellationToken cancellationToken)
    {
        _latch.EnterRead();
        try { RequireEmptyTree(); }
        finally { _latch.ExitRead(); }

        var writer = new BTreeBulkWriter(_storage, _latch, _objectId);
        int count = 0;
        foreach (var (key, reference, stamp) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key.Length > MaxKeyLength || !writer.TryAppend(key.Encoded.Span, reference, stamp.Value))
            { throw new IndexException(ErrorMessages.SortedBuildInput); }
            count++;
            if (writer.FullLeaves < batchLeaves) { continue; }

            using (var bracket = _storage.BeginTransaction())
            {
                _latch.EnterWrite();
                try { writer.Write(bracket); }
                finally { _latch.ExitWrite(); }
                bracket.Commit(awaitDurability: false);
            }
            _storage.ConfirmPendingCommits(byteLimit);
            yield return count;
            count = 0;
        }

        using (var final = _storage.BeginTransaction())
        {
            _latch.EnterWrite();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireEmptyTree();
                writer.Finish(final, RootPageId);
            }
            finally { _latch.ExitWrite(); }
            final.Commit(awaitDurability: false);
        }
        _storage.ConfirmPendingCommits(byteLimit);
    }

    private void RequireEmptyTree()
    {
        using var handle = _storage.PageManager.GetPage((PageId)RootPageId);
        var root = OpenNode(handle.Page.AsBodySpan(), RootPageId);
        if (!root.IsLeaf || root.EntryCount != 0) { throw new IndexException(ErrorMessages.SortedBuildTarget); }
    }
}
