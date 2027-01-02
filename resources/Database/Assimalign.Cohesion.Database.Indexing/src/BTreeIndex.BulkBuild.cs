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

    /// <summary>
    /// Prepares sorted batches for a caller that controls admission and commits each storage transaction.
    /// </summary>
    /// <param name="entries">Entries in strictly ascending order of key, reference, writer and step.
    /// The source may reuse key and payload buffers between entries.</param>
    /// <param name="entriesPerBatch">Maximum number of entries to consume in a batch.</param>
    /// <param name="cancellationToken">Cancels between entries and before writes.</param>
    /// <returns>The batches in order. The caller writes each one in a transaction of its own and
    /// commits it before taking the next.</returns>
    /// <remarks>
    /// The caller commits the creation of the empty tree before beginning, excludes readers and
    /// other writers throughout and retires the owner if the build fails. A batch writes only
    /// completed leaves. The last batch also writes the unfinished pages and installs the root.
    /// The caller confirms all commits before publication.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The entries are null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The entry bound is not positive.</exception>
    /// <exception cref="IndexException">An entry is too large, out of order, or the tree is not empty.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public IEnumerable<BTreeBuildBatch> BulkBuild(IEnumerable<BTreeBuildEntry> entries, int entriesPerBatch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(entriesPerBatch);
        return PrepareBatches(entries, entriesPerBatch, cancellationToken);
    }

    private IEnumerable<BTreeBuildBatch> PrepareBatches(IEnumerable<BTreeBuildEntry> entries, int entriesPerBatch,
        CancellationToken cancellationToken)
    {
        var writer = StartBulkBuild();
        int count = 0;
        foreach (var entry in entries)
        {
            // Look ahead by one so that an exact multiple installs in the last batch.
            if (count == entriesPerBatch)
            {
                yield return new(this, writer, count, last: false, cancellationToken);
                count = 0;
            }
            AppendEntry(writer, entry, cancellationToken);
            count++;
        }
        yield return new(this, writer, count, last: true, cancellationToken);
    }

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
        var writer = StartBulkBuild();
        int count = 0;
        foreach (var entry in entries)
        {
            AppendEntry(writer, entry, cancellationToken);
            count++;
            if (writer.FullLeaves < batchLeaves) { continue; }

            using (var bracket = _storage.BeginTransaction())
            {
                WriteBatch(writer, bracket, false, cancellationToken);
                bracket.Commit(awaitDurability: false);
            }
            _storage.ConfirmPendingCommits(byteLimit);
            yield return count;
            count = 0;
        }

        using (var final = _storage.BeginTransaction())
        {
            WriteBatch(writer, final, true, cancellationToken);
            final.Commit(awaitDurability: false);
        }
        _storage.ConfirmPendingCommits(byteLimit);
    }

    private BTreeBulkWriter StartBulkBuild()
    {
        _latch.EnterRead();
        try { RequireEmptyTree(); }
        finally { _latch.ExitRead(); }
        return new BTreeBulkWriter(_storage, _latch, _objectId);
    }

    private static void AppendEntry(BTreeBulkWriter writer, in BTreeBuildEntry entry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateEntry(entry.Key.Length, entry.Payload.Length);
        if (!writer.TryAppend(entry.Key.Encoded.Span, entry.EntryReference, entry.Version.Writer.Value,
            entry.Version.Step, entry.Payload.Span, entry.Deleter.Value))
        { throw new IndexException(ErrorMessages.SortedBuildInput); }
    }

    internal void WriteBatch(BTreeBulkWriter writer, StorageTransaction bracket, bool final, CancellationToken token)
    {
        _latch.EnterWrite();
        try
        {
            token.ThrowIfCancellationRequested();
            if (!final) { writer.Write(bracket); return; }
            RequireEmptyTree();
            writer.Finish(bracket, RootPageId);
        }
        finally { _latch.ExitWrite(); }
    }

    private void RequireEmptyTree()
    {
        using var handle = _storage.PageManager.GetPage((PageId)RootPageId);
        var root = OpenNode(handle.Page.AsBodySpan(), RootPageId);
        if (!root.IsLeaf || root.EntryCount != 0) { throw new IndexException(ErrorMessages.SortedBuildTarget); }
    }
}
