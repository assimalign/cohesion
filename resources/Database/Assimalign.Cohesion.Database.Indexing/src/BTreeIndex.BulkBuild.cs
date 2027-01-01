using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class BTreeIndex
{
    // Eight pages are 64 KiB of journal, small beside any checkpoint size.
    private const int bulkBatchLeaves = 8;
    private const int bulkConfirmationBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Loads live and ended versions into a new, empty tree that no reader uses yet.
    /// Each full batch writes eight completed leaves in one storage transaction.
    /// </summary>
    /// <param name="entries">Entries in strictly ascending order of unsigned key bytes,
    /// unsigned reference, writer and step. The tree copies the key and payload before
    /// taking the next entry, so the source can reuse both buffers.</param>
    /// <param name="cancellationToken">Cancels between entries and before installation.</param>
    /// <returns>The number of entries consumed for each full batch. Enumerate once.
    /// The caller can checkpoint after each batch. Advance until the enumerator returns
    /// false to install the tree.</returns>
    /// <remarks>
    /// <para>
    /// The build starts with the first advance. It fills each page to 90 percent to leave
    /// room for later inserts. The builder owns duplicate detection.
    /// </para>
    /// <para>
    /// The written pages belong to the tree's object. The tree stays empty until installation.
    /// The caller commits the creation of the index and keeps other writers away throughout.
    /// If enumeration fails or stops early, the caller retires the object to release its pages.
    /// </para>
    /// <para>
    /// Batches and installation commit without waiting for the disk. The build waits after
    /// a batch when at least 16 MiB of the journal is still pending. The caller makes a
    /// waiting commit on this storage before making the index visible.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The entries are null.</exception>
    /// <exception cref="IndexException">A key or payload is too large, entries are out of
    /// order (CK06108), or the tree holds entries (CK06109).</exception>
    /// <exception cref="StorageOfflineException">The storage is offline or could not
    /// confirm its journal.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public IEnumerable<int> BulkBuild(IEnumerable<BTreeBuildEntry> entries,
        CancellationToken cancellationToken = default)
        => BulkBuild(entries, bulkBatchLeaves, bulkConfirmationBytes, cancellationToken);

    // Tests build trees of several levels in small batches.
    internal IEnumerable<int> BulkBuild(IEnumerable<BTreeBuildEntry> entries,
        int batchLeaves, int byteLimit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return BuildBatches(entries, batchLeaves, byteLimit, cancellationToken);
    }

    private IEnumerable<int> BuildBatches(IEnumerable<BTreeBuildEntry> entries,
        int batchLeaves, int byteLimit, CancellationToken cancellationToken)
    {
        _latch.EnterRead();
        try { RequireEmptyTree(); }
        finally { _latch.ExitRead(); }

        var writer = new BTreeBulkWriter(_storage, _latch, _objectId);
        int count = 0;
        foreach (var (key, reference, stamp, deleter, payload) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateEntry(key.Length, payload.Length);
            if (!writer.TryAppend(key.Encoded.Span, reference, stamp.Writer.Value, stamp.Step,
                payload.Span, deleter.Value))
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
