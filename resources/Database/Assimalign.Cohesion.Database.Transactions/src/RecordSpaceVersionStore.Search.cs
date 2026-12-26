using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Transactions;

// The versions that were deleted before the database was opened. An open that has no writer to undo
// reads no page for them, so their space waits until this search finds them while the database is used.
public sealed partial class RecordSpaceVersionStore
{
    private const int pagesPerHold = 16;
    private const int readRetries = 3;

    // A page that is not in memory can take long, so a hold of the apply gate also ends by the clock.
    private static readonly long _maximumSearchHold = Stopwatch.Frequency / 1000;

    // The apply gate guards these. The page numbers are read outside it too.
    private TransactionSequence _searchFloor;
    private int _searchRetries;
    private bool _searchSkipped;
    private long _searchNext;
    private long _searchEnd;

    // Waits until a purge that throws nothing else takes it.
    private ExceptionDispatchInfo? _searchFailure;

    /// <summary>
    /// Gets a value indicating whether pages are left that the search has not looked at.
    /// </summary>
    internal bool HasSearchWork => Volatile.Read(ref _searchNext) < Volatile.Read(ref _searchEnd);

    /// <summary>
    /// Makes the pages of the opened storage wait for the search. Every writer below the floor has
    /// committed, and no writer of this process gets a sequence below it.
    /// </summary>
    internal void StartSearch(TransactionSequence floor)
    {
        _searchFloor = floor;
        _searchRetries = 0;
        _searchSkipped = false;
        _searchFailure = null;
        _searchNext = 1;
        Volatile.Write(ref _searchEnd, _storage.PageManager.PageCount);
    }

    /// <summary>
    /// Goes on with the search in short holds of the apply gate, and stops after <paramref name="limit"/>
    /// pages. The versions it finds wait for the next prune round.
    /// </summary>
    /// <remarks>
    /// The search skips a damaged page. An I/O error or a full page cache may pass, so the first three
    /// of a search end their visit and the next visit reads the page again. Later ones are skipped too.
    /// <see cref="TakeSearchFailure"/> returns the failures that ended a visit and the first skipped page.
    /// </remarks>
    /// <param name="limit">The most pages to look at.</param>
    /// <param name="finish">True to go on while a checkpoint is due. The search writes nothing that has
    /// to wait for it. False to stop and let the checkpoint in.</param>
    /// <param name="cancellationToken">Observed between two holds.</param>
    /// <returns>The number of versions found.</returns>
    internal async ValueTask<int> SearchAsync(int limit, bool finish, CancellationToken cancellationToken)
    {
        int found = 0;
        var versions = new List<PrunableVersion>();
        try
        {
            for (int visited = 0; visited < limit && HasSearchWork;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (visited != 0) { _applyGate.LetBlockedThreadEnter(); }
                try { await _applyGate.WaitAsync(cancellationToken, "VersionSearch", drain: finish, waitForAdmission: false).ConfigureAwait(false); }
                catch (TransactionAdmissionCanceledException) when (!cancellationToken.IsCancellationRequested) { break; }

                long until = Stopwatch.GetTimestamp() + _maximumSearchHold;
                TransactionCheckpointInterlock.Ownership? ownership = null;
                try
                {
                    ownership = _applyGate.MarkOwnership();
                    for (int count = 0; count < pagesPerHold && visited < limit && HasSearchWork; count++)
                    {
                        if (count != 0 && Stopwatch.GetTimestamp() >= until) { break; }
                        versions.Clear();
                        try { SearchPage((PageId)_searchNext, versions); }
                        catch (Exception exception) when (exception is StorageCorruptionException or StorageIOException or IOException)
                        {
                            bool retry = exception is not StorageCorruptionException && _searchRetries < readRetries;
                            if (retry || !_searchSkipped) { Volatile.Write(ref _searchFailure, ExceptionDispatchInfo.Capture(exception)); }
                            if (retry)
                            {
                                _searchRetries++;
                                return found;
                            }
                            _searchSkipped = true;
                        }

                        if (versions.Count != 0)
                        {
                            lock (_sync)
                            {
                                foreach (var version in versions) { _prunable.Add(version); }
                            }
                            found += versions.Count;
                        }

                        // Only now, so that whoever sees the end of the search sees all of its versions.
                        Volatile.Write(ref _searchNext, _searchNext + 1);
                        visited++;
                    }
                }
                finally
                {
                    try { _applyGate.Release(); }
                    finally { ownership?.Dispose(); }
                }
            }
        }
        catch (Exception exception) when (exception is not (ObjectDisposedException or OperationCanceledException or OutOfMemoryException)
            && !cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref _searchFailure, ExceptionDispatchInfo.Capture(exception));
        }

        return found;
    }

    /// <summary>
    /// Takes the failure of the search that nobody has reported. A purge asks last, so that a failure
    /// of its own does not hide this one: it then waits for the next purge.
    /// </summary>
    internal ExceptionDispatchInfo? TakeSearchFailure() => Interlocked.Exchange(ref _searchFailure, null);

    // The apply gate keeps every writer out, so the page keeps its owner and slots while it is read. It may
    // have been freed or used again since the open. Its versions then belong to writers above the floor.
    private void SearchPage(PageId pageId, List<PrunableVersion> versions)
    {
        if (!_storage.FreeSpaceMap.IsAllocated(pageId)) { return; }
        using var handle = _storage.PageManager.GetPage(pageId);
        var page = handle.Page;
        if (page.Type != PageType.Data) { return; }

        Span<byte> stamp = stackalloc byte[RecordVersionStamp.HeaderSize];
        ulong ownerId = page.OwnerId;
        var slots = new SlottedPage(page);
        int slotCount = slots.SlotCount;
        for (int slot = 0; slot < slotCount; slot++)
        {
            int length = slots.GetSlotLength(slot);
            if (length == 0) { continue; }
            if (length < stamp.Length) { throw ShortRecord(pageId, slot, length); }
            slots.ReadSlot(slot, stamp);
            var (_, deleter) = RecordVersionStamp.ReadStamps(stamp);
            if (deleter != TransactionSequence.None && deleter < _searchFloor)
            {
                versions.Add(new PrunableVersion(deleter.Value, ownerId, _records.PackLocation(pageId, slot)));
            }
        }
    }
}
