using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions.Internal;
using LedgerEntry = Assimalign.Cohesion.Database.Transactions.Internal.UndoLedger.Entry;
using LedgerEntryKind = Assimalign.Cohesion.Database.Transactions.Internal.UndoLedger.Kind;

/// <summary>
/// Tracks physical record and index effects over a record space whose versions
/// carry the shared 16-byte writer/deleter stamp prefix. Payloads remain in the
/// record space; the ledger supplies logical undo and safe space reclamation.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("RecordSpaceVersionStore")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.RecordSpaceVersionStore.DebugView))]
public sealed partial class RecordSpaceVersionStore : VersionStore
{
    // A logical transaction can span a streamed object larger than RAM. Physical
    // undo/reclamation must bound the page pre-images a storage bracket retains independently of it.
    private const int mutationBatchSize = 64;
    private const long pendingCommitByteLimit = 16 * 1024 * 1024;

    // The clean-up keeps the apply gate as long as it waited for it, at most this long.
    private static readonly long _maximumPruneHold = Stopwatch.Frequency / 10;
    private readonly Storage _storage;
    private readonly TransactionRecordSpace _records;
    private readonly TransactionCheckpointInterlock _applyGate;
    private readonly Dictionary<ulong, UndoLedger> _ledger = new();
    private readonly PrunableVersions _prunable = new();
    private ExceptionDispatchInfo? _unreadable;
    private readonly HashSet<ulong> _pendingAbortedPurges = new();
    private readonly object _sync = new();
    private Dictionary<ulong, UndoScopes>? _undoScopes;

    // One statement holds the apply gate. Record captures where its entries start, so a
    // statement that records nothing costs nothing.
    private TransactionSequence _statementWriter;
    private UndoLedger.Mark? _statementStart;
    internal UndoLedgerBudget LedgerBudget { get; }

    internal long LedgerBytes(TransactionSequence writer)
    {
        lock (_sync) { return _ledger.TryGetValue(writer.Value, out var ledger) ? ledger.Bytes : 0; }
    }

    internal long SpilledLedgerBytes(TransactionSequence writer)
    {
        lock (_sync) { return _ledger.TryGetValue(writer.Value, out var ledger) ? ledger.SpilledBytes : 0; }
    }

    internal void ReleaseLedgers()
    {
        lock (_sync)
        {
            foreach (var ledger in _ledger.Values) { ledger.Dispose(); }
            _ledger.Clear();
            _undoScopes?.Clear();
        }
    }

    // Test-only progress seam after an undo batch mutates records and releases page
    // latches, before its physical commit. No store/model monitor is held here.
    internal Action? UndoBatchApplied { get; set; }
    internal Action? PruneBatchApplied { get; set; }

    // These seams require exclusive admission for this writer; physical undo also holds the
    // apply gate. When both are needed, the gate precedes _sync, and _sync
    // is released before storage/page/index latches or callbacks. No model lock is acquired
    // here. Other transactions ignore this active writer's creates and tombstones throughout
    // every batch; its manager registration keeps their horizons and pruning fences intact.
    internal TransactionUndoMarker CreateMarker(TransactionSequence writer)
    {
        lock (_sync)
        {
            _undoScopes ??= new();
            if (!_undoScopes.TryGetValue(writer.Value, out var scopes))
            {
                scopes = new UndoScopes();
                _undoScopes.Add(writer.Value, scopes);
            }
            var marker = new TransactionUndoMarker(LedgerEnd(writer));
            scopes.Markers.Add(marker);
            return marker;
        }
    }

    internal void ValidateMarker(TransactionSequence writer, TransactionUndoMarker marker)
    {
        lock (_sync)
        {
            if (_undoScopes is null || !_undoScopes.TryGetValue(writer.Value, out var scopes) ||
                !scopes.Markers.Contains(marker))
            { throw new TransactionUndoException("CK04008", ErrorMessages.UndoMarkerInvalid); }
            if (scopes.Pending is not null && scopes.Markers.IndexOf(marker) > scopes.Markers.IndexOf(scopes.Pending))
            { throw new TransactionUndoException("CK04009", ErrorMessages.PartialUndoPending); }
        }
    }

    internal bool ReleaseMarker(TransactionSequence writer, TransactionUndoMarker marker)
    {
        lock (_sync)
        {
            ValidateMarker(writer, marker);
            var scopes = _undoScopes![writer.Value];
            int index = scopes.Markers.IndexOf(marker);
            scopes.Markers.RemoveRange(index, scopes.Markers.Count - index);
            if (scopes.Markers.Count == 0) { _undoScopes.Remove(writer.Value); }
            return scopes.Markers.Count != 0;
        }
    }

    // A failed statement physically restores its bracket and must forget its ledger suffix:
    // later same-writer slot reuse must not turn stale entries into undo of unrelated work.
    // Track even before the first marker, without taking a lock at statement entry.
    internal void BeginStatement(TransactionSequence writer)
    {
        _statementWriter = writer;
        _statementStart = null;
    }

    internal void EndStatement() => _statementWriter = TransactionSequence.None;

    internal void DiscardStatementSuffix(TransactionSequence writer)
    {
        if (_statementStart is not { } start) { return; }
        UndoLedger? entries;
        lock (_sync) { _ledger.TryGetValue(writer.Value, out entries); }
        if (entries is null) { return; }
        // The apply gate freezes the writer's stream. No store monitor spans a model
        // callback; models can take their own cache monitor while restoring memory.
        try { entries.RestoreMemory(start, writer); }
        catch
        {
            lock (_sync)
            {
                if (_undoScopes?.TryGetValue(writer.Value, out var scopes) == true)
                { scopes.Pending = scopes.Markers[^1]; }
            }
            throw;
        }
        entries.Truncate(start);
    }

    internal void RecordMemoryUndo(TransactionSequence writer, RecordVersionIndex undo)
        => Record(writer, new LedgerEntry(LedgerEntryKind.Memory, 0, undo));

    private UndoLedger.Mark LedgerEnd(TransactionSequence writer)
        => _ledger.TryGetValue(writer.Value, out var entries) ? entries.End : default;

    internal void BeginRollbackToMarker(TransactionSequence writer, TransactionUndoMarker marker)
    {
        lock (_sync)
        {
            ValidateMarker(writer, marker);
            var scopes = _undoScopes![writer.Value];
            scopes.Pending = marker;
            int index = scopes.Markers.IndexOf(marker) + 1;
            scopes.Markers.RemoveRange(index, scopes.Markers.Count - index);
            scopes.EarlierTombstones = null;
        }
    }

    internal bool BuildRollbackLookup(TransactionSequence writer, TransactionUndoMarker marker)
    {
        UndoLedger? entries;
        lock (_sync) { _ledger.TryGetValue(writer.Value, out entries); }

        // Admitted control alone freezes this writer's ledger, excluding its statements
        // and end. This work needs neither the database apply gate nor _sync, so other
        // writers can apply and commit meanwhile.
        bool physical = false;
        HashSet<LedgerEntry>? earlier = null;
        if (entries is not null)
        {
            for (long start = marker.Start.Position; start < entries.Position && !physical; start = entries.Next(start))
            {
                physical = entries.KindAt(start) != LedgerEntryKind.Memory;
            }
            if (physical && entries.FirstTombstone < marker.Start.Position) { earlier = FindEarlierTombstones(entries, marker.Start); }
        }

        lock (_sync) { _undoScopes![writer.Value].EarlierTombstones = earlier; }
        return physical;
    }

    // A repeated delete by one writer records a second tombstone for a version it already
    // tombstoned before the marker. Undo must then keep the first one. Such pairs are rare, and
    // either side can hold more entries than memory does. So the entries after the marker set
    // bits in a filter, and only the earlier tombstones that hit one are kept. A chance hit
    // keeps an entry no later one equals, which changes nothing.
    private static HashSet<LedgerEntry>? FindEarlierTombstones(UndoLedger entries, UndoLedger.Mark marker)
    {
        var filter = new TombstoneFilter(entries.Count - marker.Count);
        bool any = false;
        for (long start = marker.Position; start < entries.Position; start = entries.Next(start))
        {
            if (!UndoLedger.IsTombstone(entries.KindAt(start))) { continue; }
            filter.Add(TombstoneComparer.GetLongHashCode(entries.Read(start)));
            any = true;
        }
        if (!any) { return null; }

        HashSet<LedgerEntry>? earlier = null;
        for (long start = entries.FirstTombstone; start < marker.Position; start = entries.Next(start))
        {
            if (!UndoLedger.IsTombstone(entries.KindAt(start))) { continue; }
            var entry = entries.Read(start);
            if (!filter.Contains(TombstoneComparer.GetLongHashCode(entry))) { continue; }
            // The set outlives the bytes a key points to.
            (earlier ??= new(TombstoneComparer.Instance)).Add(entry.Key.IsEmpty ? entry : entry with { Key = entry.Key.ToArray() });
        }
        return earlier;
    }

    internal async ValueTask RollbackToMarkerUnderGateAsync(TransactionSequence writer, TransactionUndoMarker marker)
    {
        UndoLedger? entries;
        HashSet<LedgerEntry>? earlier;
        lock (_sync)
        {
            _ledger.TryGetValue(writer.Value, out entries);
            earlier = _undoScopes![writer.Value].EarlierTombstones;
        }

        if (entries is not null)
        {
            await UndoSuffixAsync(writer, entries, marker.Start.Position, earlier, partial: true, CancellationToken.None).ConfigureAwait(false);
        }

        lock (_sync)
        {
            var scopes = _undoScopes![writer.Value];
            scopes.Pending = null;
            scopes.EarlierTombstones = null;
        }
    }

    internal RecordSpaceVersionStore(Storage storage, TransactionRecordSpace records, TransactionCheckpointInterlock applyGate,
        UndoLedgerBudget? ledgerBudget = null)
    {
        LedgerBudget = ledgerBudget ?? new UndoLedgerBudget();
        _storage = storage;
        _records = records;
        _applyGate = applyGate;
    }

    /// <summary>
    /// Gets the number of in-flight ledger entries plus retained prunable
    /// versions (test observability: "version-store size"). Versions deleted before the open
    /// count from when the search has found them.
    /// </summary>
    public int TrackedVersionCount
    {
        get
        {
            lock (_sync)
            {
                long count = _prunable.Count;

                foreach (var entries in _ledger.Values)
                {
                    count += entries.Count;
                }

                return (int)Math.Min(int.MaxValue, count);
            }
        }
    }

    /// <summary>
    /// Gets the writers whose abort-time undo did not complete and is retried
    /// by the version-purge worker.
    /// </summary>
    public IReadOnlyCollection<ulong> PendingAbortedPurges
    {
        get
        {
            lock (_sync)
            {
                return [.. _pendingAbortedPurges];
            }
        }
    }

    /// <summary>
    /// Records that <paramref name="writer"/> created the version at the given
    /// location (an insert or an update's new version). Called inside the
    /// statement's apply bracket.
    /// </summary>
    /// <param name="writer">The transaction creating the version.</param>
    /// <param name="pageId">The page containing the version.</param>
    /// <param name="slotIndex">The version's slot within the page.</param>
    /// <remarks>The caller keeps the page allocated while <see cref="StoragePageManager.GetPageOwner"/>
    /// reads its owner, reloading the page if necessary. A failed read leaves the ledger unchanged.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The page offset is outside the stream address range.</exception>
    /// <exception cref="StorageIOException">The location does not name an allocated Data page or the page cannot be loaded.</exception>
    /// <exception cref="StorageCorruptionException">The reloaded page fails validation.</exception>
    /// <exception cref="StorageFormatException">The recovered view encounters an unsupported journal format.</exception>
    /// <exception cref="StorageTransactionException">Nested mutable page scopes conflict across threads.</exception>
    /// <exception cref="StorageOfflineException">Storage refuses write-back during a reload.</exception>
    /// <exception cref="ObjectDisposedException">The pool or stream has been disposed.</exception>
    /// <exception cref="IOException">The underlying storage fails during a reload.</exception>
    /// <exception cref="NotSupportedException">The underlying storage cannot perform the required I/O.</exception>
    /// <exception cref="ThreadInterruptedException">The thread was interrupted while waiting for the page.</exception>
    /// <exception cref="TransactionUndoLimitException">The entry would exceed the writer's undo limit.</exception>
    /// <exception cref="OperationCanceledException">A read from the recovered view was canceled.</exception>
    public void RecordCreated(TransactionSequence writer, PageId pageId, int slotIndex)
        => RecordRow(writer, LedgerEntryKind.Created, pageId, slotIndex);

    /// <summary>
    /// Records that <paramref name="writer"/> tombstoned the version at the
    /// given location (a delete, or the old version of an update).
    /// </summary>
    /// <param name="writer">The transaction tombstoning the version.</param>
    /// <param name="pageId">The page containing the version.</param>
    /// <param name="slotIndex">The version's slot within the page.</param>
    /// <remarks>The caller keeps the page allocated while <see cref="StoragePageManager.GetPageOwner"/>
    /// reads its owner, reloading the page if necessary. A failed read leaves the ledger unchanged.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The page offset is outside the stream address range.</exception>
    /// <exception cref="StorageIOException">The location does not name an allocated Data page or the page cannot be loaded.</exception>
    /// <exception cref="StorageCorruptionException">The reloaded page fails validation.</exception>
    /// <exception cref="StorageFormatException">The recovered view encounters an unsupported journal format.</exception>
    /// <exception cref="StorageTransactionException">Nested mutable page scopes conflict across threads.</exception>
    /// <exception cref="StorageOfflineException">Storage refuses write-back during a reload.</exception>
    /// <exception cref="ObjectDisposedException">The pool or stream has been disposed.</exception>
    /// <exception cref="IOException">The underlying storage fails during a reload.</exception>
    /// <exception cref="NotSupportedException">The underlying storage cannot perform the required I/O.</exception>
    /// <exception cref="ThreadInterruptedException">The thread was interrupted while waiting for the page.</exception>
    /// <exception cref="TransactionUndoLimitException">The entry would exceed the writer's undo limit.</exception>
    /// <exception cref="OperationCanceledException">A read from the recovered view was canceled.</exception>
    public void RecordTombstoned(TransactionSequence writer, PageId pageId, int slotIndex)
        => RecordRow(writer, LedgerEntryKind.Tombstoned, pageId, slotIndex);

    // The statement still holds the write gate and owns the page. Release the
    // pin before taking the ledger monitor. A retry must use this original owner.
    private void RecordRow(TransactionSequence writer, LedgerEntryKind kind, PageId pageId, int slotIndex)
    {
        ulong ownerId = _storage.PageManager.GetPageOwner(pageId);
        Record(writer, new LedgerEntry(kind, _records.PackLocation(pageId, slotIndex), OwnerId: ownerId));
    }

    /// <summary>
    /// Records that <paramref name="writer"/> inserted an index entry — the
    /// index-side mirror of <see cref="RecordCreated"/>, so a logical rollback
    /// physically erases the aborted writer's entries from the index too.
    /// </summary>
    /// <param name="writer">The transaction creating the index entry.</param>
    /// <param name="index">The index's stamp-verified undo adapter; reuse a stable identity or equality for each logical index while markers are live.</param>
    /// <param name="key">The encoded key; a private copy is retained for undo.</param>
    /// <param name="entryReference">The index entry's record reference.</param>
    public void RecordIndexEntryCreated(TransactionSequence writer, RecordVersionIndex index, ReadOnlyMemory<byte> key, ulong entryReference)
        => Record(writer, new LedgerEntry(LedgerEntryKind.IndexEntryCreated, entryReference, index, key));

    /// <summary>
    /// Records that <paramref name="writer"/> tombstoned an index entry —
    /// the index-side mirror of <see cref="RecordTombstoned"/>, so a logical
    /// rollback restores the entry's deleter stamp.
    /// </summary>
    /// <param name="writer">The transaction tombstoning the index entry.</param>
    /// <param name="index">The index's stamp-verified undo adapter; reuse a stable identity or equality for each logical index while markers are live.</param>
    /// <param name="key">The encoded key; a private copy is retained for undo.</param>
    /// <param name="entryReference">The index entry's record reference.</param>
    public void RecordIndexEntryTombstoned(TransactionSequence writer, RecordVersionIndex index, ReadOnlyMemory<byte> key, ulong entryReference)
        => Record(writer, new LedgerEntry(LedgerEntryKind.IndexEntryTombstoned, entryReference, index, key));

    /// <summary>
    /// Gets the position the next effect of <paramref name="writer"/> gets in its undo ledger.
    /// </summary>
    /// <param name="writer">An active transaction.</param>
    /// <returns>The end of the ledger, or 0 when the writer has recorded no effect. A rollback to a
    /// savepoint and a failed statement move the end back.</returns>
    public long GetLedgerPosition(TransactionSequence writer)
    {
        lock (_sync) { return LedgerEnd(writer).Position; }
    }

    /// <summary>
    /// Reads the index entries that <paramref name="writer"/> created with adapters of one type, oldest
    /// first. An adapter that owns no index makes its entries a list which grows, spills and rolls back
    /// with the transaction.
    /// </summary>
    /// <typeparam name="TIndex">The type of the adapters.</typeparam>
    /// <param name="writer">An active transaction. Call the method within
    /// <see cref="TransactionCoordinator.ReadOwnWrites"/>, so that no rollback takes the ledger away.</param>
    /// <param name="position">Where to begin: 0, or a position from this method or from
    /// <see cref="GetLedgerPosition"/>. The method moves it past the effects it read.</param>
    /// <param name="entries">Receives the adapter, the entry reference and the position of each entry.</param>
    /// <param name="keys">Receives a copy of the key of each entry, at the place of the entry. Without
    /// room it is left alone, otherwise it needs as much room as <paramref name="entries"/>.</param>
    /// <returns>The number of entries read. It can be 0 before the end, because one call passes a limited
    /// number of other effects. The end is where <paramref name="position"/> has reached
    /// <see cref="GetLedgerPosition"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="position"/> is negative, or
    /// <paramref name="keys"/> has less room than <paramref name="entries"/>, but some.</exception>
    /// <exception cref="StorageTempException">A temporary file of the ledger cannot be read.</exception>
    public int ReadIndexEntriesCreated<TIndex>(TransactionSequence writer, ref long position,
        Span<(TIndex Index, ulong EntryReference, long Position)> entries, Span<ReadOnlyMemory<byte>> keys = default)
        where TIndex : RecordVersionIndex
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        if (!keys.IsEmpty) { ArgumentOutOfRangeException.ThrowIfLessThan(keys.Length, entries.Length); }
        UndoLedger? ledger;
        lock (_sync) { _ledger.TryGetValue(writer.Value, out ledger); }
        return ledger?.ReadCreated(ref position, entries, keys) ?? 0;
    }

    /// <summary>
    /// Completes a committed writer's ledger: created versions are permanent
    /// (nothing to track), tombstoned versions move to the prunable set — they
    /// are reclaimable once the oldest snapshot bound passes the writer.
    /// </summary>
    /// <remarks>
    /// The transaction has committed, so a temporary file that cannot be read back does not
    /// fail it. The storage reports the failure. The engine can also close the files: nothing
    /// waits for this read, because the commit is over. The tombstones the store did not get to
    /// keep their space until the storage is opened again, whose search finds them.
    /// </remarks>
    internal void OnCommitted(TransactionSequence writer)
    {
        UndoLedger? entries;
        lock (_sync)
        {
            _undoScopes?.Remove(writer.Value);
            _ledger.Remove(writer.Value, out entries);
        }
        if (entries is null) { return; }

        using (entries)
        {
            try { RetainTombstones(writer, entries); }
            catch (Exception exception) when (exception is StorageTempException or ObjectDisposedException) { }
        }
    }

    // Reads the detached ledger outside the monitor, which a long one would hold for seconds.
    private void RetainTombstones(TransactionSequence writer, UndoLedger entries)
    {
        Span<PrunableVersion> batch = stackalloc PrunableVersion[mutationBatchSize];
        int count = 0;
        for (long start = entries.FirstTombstone; start < entries.Position; start = entries.Next(start))
        {
            if (entries.KindAt(start) != LedgerEntryKind.Tombstoned) { continue; }
            var entry = entries.Read(start);
            batch[count++] = new PrunableVersion(writer.Value, entry.OwnerId, entry.Location);
            if (count == batch.Length)
            {
                Requeue(batch, ulong.MaxValue);
                count = 0;
            }
        }
        Requeue(batch[..count], ulong.MaxValue);
    }

    /// <inheritdoc />
    protected override ValueTask AppendVersionCoreAsync(ulong objectId, ulong entryId, ReadOnlyMemory<byte> payload, TransactionSequence writer, CancellationToken cancellationToken)
    {
        // The record space holds the payload; the contract member records the
        // creation in the ledger (entryId is the packed location).
        var (pageId, _) = _records.UnpackLocation(entryId);
        ulong ownerId = _storage.PageManager.GetPageOwner(pageId);
        if (objectId != ownerId)
        {
            throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.VersionOwnerMismatch, objectId, ownerId), nameof(objectId));
        }
        Record(writer, new LedgerEntry(LedgerEntryKind.Created, entryId, OwnerId: ownerId));
        return default;
    }

    /// <inheritdoc />
    protected override ValueTask<ReadOnlyMemory<byte>?> GetVisibleVersionCoreAsync(ulong objectId, ulong entryId, TransactionSnapshot snapshot, CancellationToken cancellationToken)
    {
        var (pageId, slotIndex) = _records.UnpackLocation(entryId);

        // A reclaimed location (a deleted or reverted slot, a freed or reallocated page) has
        // no visible version; a page that fails its checksum or cannot be read throws (#1342).
        if (!TryReadStamps(pageId, slotIndex, objectId, out var writer, out var deleter, out var record))
        {
            return new ValueTask<ReadOnlyMemory<byte>?>((ReadOnlyMemory<byte>?)null);
        }

        bool visible = snapshot.IsVisible(writer)
            && (deleter == TransactionSequence.None || !snapshot.IsVisible(deleter));

        // Typed null: a bare null here converts through ReadOnlyMemory's implicit
        // operator from a null array, which reads as an empty visible version.
        return new ValueTask<ReadOnlyMemory<byte>?>(visible ? record : (ReadOnlyMemory<byte>?)null);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Physically reclaims committed-tombstoned versions whose deleter is below
    /// <paramref name="oldestActive"/>: every live and future snapshot admits
    /// the deleter, so no one can see the version again. Each candidate is
    /// verified against its current stamps before removal.
    /// </para>
    /// <para>
    /// A candidate whose page cannot be read (a failed checksum, a malformed page, an I/O error)
    /// stays tracked and the round goes on. Other candidates are reclaimed and their batches
    /// commit. The first such failure is rethrown once the round is done, so the purge worker
    /// reports the page and retries it. Without that, one unreadable page would stop
    /// reclamation for the whole record space: the pass would throw at it every time, roll back
    /// the candidates batched with it and never reach the ones after it (#1342).
    /// </para>
    /// <para>
    /// The search for versions that were deleted before the open ends first, so that this call
    /// reclaims those as well.
    /// </para>
    /// </remarks>
    protected override async ValueTask<long> PruneCoreAsync(TransactionSequence oldestActive, CancellationToken cancellationToken)
    {
        await SearchAsync(int.MaxValue, finish: true, cancellationToken).ConfigureAwait(false);
        StartPruneRound();
        var visit = await PruneRoundAsync(oldestActive, int.MaxValue, cancellationToken).ConfigureAwait(false);
        (visit.Failure ?? TakeSearchFailure())?.Throw();
        return visit.Pruned;
    }

    /// <summary>
    /// Gets a value indicating whether the current round has versions it has not looked at.
    /// </summary>
    internal bool HasPruneWork => _prunable.HasWork;

    /// <summary>
    /// Gets the number of committed tombstones that wait for the prune bound or for their turn.
    /// </summary>
    internal int PrunableCount
    {
        get { lock (_sync) { return _prunable.Count; } }
    }

    /// <summary>
    /// Starts a round over every version that waits now. A round that was still open ends.
    /// </summary>
    internal void StartPruneRound()
    {
        lock (_sync)
        {
            _prunable.StartRound();
            _unreadable = null;
        }
    }

    /// <summary>
    /// Goes on with the current round: reclaims versions below the bound in short holds of the
    /// apply gate, and stops after <paramref name="limit"/> versions or when a checkpoint wants the gate.
    /// </summary>
    /// <returns>
    /// The reclaimed count and the failure to report: the one that ended this visit, or the first
    /// read failure when the round ends. The removals before a failure are committed, so the
    /// coordinator counts them in its visit event.
    /// </returns>
    internal async ValueTask<(long Pruned, ExceptionDispatchInfo? Failure)> PruneRoundAsync(
        TransactionSequence oldestActive, int limit, CancellationToken cancellationToken)
    {
        long pruned = 0;
        int visited = 0;
        PrunableVersion[]? batch = null;
        try
        {
            while (visited < limit)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (!_prunable.Seek(oldestActive.Value)) { break; }
                }
                batch ??= new PrunableVersion[mutationBatchSize];
                long asked = Stopwatch.GetTimestamp();
                try
                {
                    await _applyGate.WaitAsync(cancellationToken, "Prune", waitForAdmission: false).ConfigureAwait(false);
                }
                catch (TransactionAdmissionCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return (pruned, null);
                }

                // Writers that make the clean-up wait may make as many dead versions meanwhile. A hold
                // as long as the wait keeps up with them; without other writers it is one batch.
                long entered = Stopwatch.GetTimestamp();
                long until = entered + Math.Min(entered - asked, _maximumPruneHold);
                TransactionCheckpointInterlock.Ownership? ownership = null;
                try
                {
                    ownership = _applyGate.MarkOwnership();
                    do
                    {
                        int count;
                        cancellationToken.ThrowIfCancellationRequested();
                        lock (_sync)
                        {
                            count = _prunable.Take(oldestActive.Value, batch.AsSpan(0, Math.Min(batch.Length, limit - visited)));
                        }

                        if (count == 0) { break; }
                        visited += count;
                        pruned += PruneBatch(batch.AsSpan(0, count));
                    }
                    while (visited < limit && !_applyGate.IsAdmissionPaused && Stopwatch.GetTimestamp() < until);
                }
                finally
                {
                    try { _applyGate.Release(); }
                    finally { ownership?.Dispose(); }
                }

                // Confirm outside the gate so a writer can enter during a flush.
                _storage.ConfirmPendingCommits(pendingCommitByteLimit);
            }
        }
        catch (Exception exception) when (exception is not (ObjectDisposedException or OperationCanceledException or OutOfMemoryException)
            && !cancellationToken.IsCancellationRequested)
        {
            return (pruned, ExceptionDispatchInfo.Capture(exception));
        }

        return (pruned, _prunable.HasWork ? null : Interlocked.Exchange(ref _unreadable, null));
    }

    // One bit per candidate in the 64-record bracket. A read failure keeps just
    // that candidate. A failed write or commit puts the entire bracket back.
    private int PruneBatch(ReadOnlySpan<PrunableVersion> batch)
    {
        int removed = 0;
        ulong kept = 0;
        try
        {
            using var bracket = _storage.BeginTransaction("Prune");
            for (int index = 0; index < batch.Length; index++)
            {
                var candidate = batch[index];
                var (pageId, slotIndex) = _records.UnpackLocation(candidate.Location);
                TransactionSequence deleter;
                bool held;
                try
                {
                    held = TryReadStamps(pageId, slotIndex, candidate.OwnerId, out _, out deleter, out _);
                }
                catch (Exception exception) when (exception is StorageCorruptionException or StorageIOException or IOException)
                {
                    // Only the read failed, so the bracket holds no change for this candidate.
                    _unreadable ??= ExceptionDispatchInfo.Capture(exception);
                    kept |= 1UL << index;
                    continue;
                }

                if (held && deleter.Value == candidate.Deleter)
                {
                    _records.Delete(bracket, pageId, slotIndex);
                    removed++;
                }
            }
            PruneBatchApplied?.Invoke();
            bracket.Commit(awaitDurability: false);
        }
        catch
        {
            // The bracket rolled back, so every version still waits.
            Requeue(batch, ulong.MaxValue);
            throw;
        }
        if (kept != 0) { Requeue(batch, kept); }
        return removed;
    }

    private void Requeue(ReadOnlySpan<PrunableVersion> batch, ulong kept)
    {
        lock (_sync)
        {
            for (int index = 0; index < batch.Length; index++)
            {
                if ((kept & (1UL << index)) != 0) { _prunable.Add(batch[index]); }
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The logical undo of an aborted writer: its created versions are deleted
    /// and its tombstones cleared, each verified against current stamps first.
    /// A failure leaves the writer queued for the version-purge worker to retry
    /// (an aborted writer's stamps must not serve snapshots, so retry is mandatory).
    /// </remarks>
    protected override async ValueTask<long> PurgeWriterCoreAsync(TransactionSequence writer, CancellationToken cancellationToken)
    {
        UndoLedger? entries;

        lock (_sync)
        {
            _undoScopes?.Remove(writer.Value);
            // Only a writer with a ledger can have tombstones to forget, and a transaction that wrote
            // nothing (a read-committed statement's snapshot pin, #1363) must not pay a scan of every
            // committed tombstone the purge has not reclaimed yet. Committed writers alone enter the
            // prunable set (OnCommitted, ScrubRecovered, SearchPage), and a deferred undo's retry re-adds its
            // ledger before it runs again.
            _ledger.Remove(writer.Value, out entries);
        }

        if (entries is null || entries.Count == 0)
        {
            entries?.Dispose();
            lock (_sync)
            {
                _pendingAbortedPurges.Remove(writer.Value);
            }

            return 0;
        }

        try
        {
            long removed = await UndoAsync(writer, entries, cancellationToken).ConfigureAwait(false);
            entries.Dispose();

            lock (_sync)
            {
                _pendingAbortedPurges.Remove(writer.Value);
            }

            return removed;
        }
        catch
        {
            // Requeue for the purge worker; the entries go back so the retry has
            // its targets.
            lock (_sync)
            {
                // End admission has drained the writer. No statement can append
                // while the detached stream belongs to whole-transaction undo.
                _ledger.Add(writer.Value, entries);

                _pendingAbortedPurges.Add(writer.Value);
            }

            throw;
        }
    }

    /// <summary>
    /// The open-time counterpart of <see cref="PurgeWriterAsync"/>, driven by
    /// recovery analysis: one pass over the record space physically deletes
    /// every version created by an unproven writer and clears every tombstone
    /// one stamped — the in-memory ledger died with the previous process, so the
    /// record space itself is the source of targets. Also seeds the prunable set
    /// with the committed tombstones the pass encounters, so pre-restart garbage
    /// is reclaimed by the purge worker. An open with no such writer skips this pass
    /// and leaves the tombstones to <see cref="SearchAsync"/>.
    /// The caller scrubs indexes separately through its model-specific index manager.
    /// </summary>
    /// <remarks>
    /// During exclusive recovery, visit every allocated Data page in physical order,
    /// including unknown and abandoned owners. Under one scan pin, capture the owner
    /// and slot count, skip dead slots and read only each live stamp. A present record
    /// shorter than a stamp is corruption. An all-zero stamp needs neither undo nor
    /// pruning. Release the pin before applying any batch. Recheck the owner and both
    /// stamps inside the mutation bracket.
    /// </remarks>
    /// <param name="aborted">The sequences the journal cannot prove committed.</param>
    /// <param name="cancellationToken">Observed between pages and slots, outside mutation brackets.</param>
    /// <returns>The number of versions physically undone.</returns>
    internal long ScrubRecovered(IReadOnlySet<TransactionSequence> aborted, CancellationToken cancellationToken = default)
    {
        var mutations = new Queue<(PageId Page, int Slot, ulong Owner, TransactionSequence Writer, TransactionSequence Deleter)>(mutationBatchSize);
        long changed = 0;

        void ApplyBatch()
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(mutations.Count, mutationBatchSize);
            using var bracket = _storage.BeginTransaction("Recovery");
            for (int i = 0; i < count; i++)
            {
                var target = mutations.Dequeue();
                if (!TryReadStamps(target.Page, target.Slot, target.Owner, out var writer, out var deleter, out var record)
                    || writer != target.Writer || deleter != target.Deleter)
                {
                    continue;
                }

                if (writer != TransactionSequence.None && aborted.Contains(writer))
                {
                    _records.Delete(bracket, target.Page, target.Slot);
                }
                else
                {
                    _records.Update(bracket, target.Page, target.Slot, RecordVersionStamp.WithoutDeleter(record.Span));
                }
                changed++;
            }
            bracket.Commit();
        }

        Span<byte> stamp = stackalloc byte[RecordVersionStamp.HeaderSize];
        long pageCount = _storage.PageManager.PageCount;
        for (long number = 1; number < pageCount; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pageId = (PageId)number;
            if (!_storage.FreeSpaceMap.IsAllocated(pageId)) { continue; }

            using (var handle = _storage.PageManager.GetPage(pageId))
            {
                var page = handle.Page;
                if (page.Type != PageType.Data) { continue; }
                ulong ownerId = page.OwnerId;
                var slots = new SlottedPage(page);
                int slotCount = slots.SlotCount;
                for (int slot = 0; slot < slotCount; slot++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int length = slots.GetSlotLength(slot);
                    if (length == 0) { continue; }
                    if (length < stamp.Length) { throw ShortRecord(pageId, slot, length); }
                    slots.ReadSlot(slot, stamp);
                    var (writer, deleter) = RecordVersionStamp.ReadStamps(stamp);
                    if ((writer != TransactionSequence.None && aborted.Contains(writer)) ||
                        (deleter != TransactionSequence.None && aborted.Contains(deleter)))
                    {
                        mutations.Enqueue((pageId, slot, ownerId, writer, deleter));
                    }
                    else if (deleter != TransactionSequence.None)
                    {
                        lock (_sync) { _prunable.Add(new PrunableVersion(deleter.Value, ownerId, _records.PackLocation(pageId, slot))); }
                    }
                }
            }

            // A single page can supply several complete batches.
            while (mutations.Count >= mutationBatchSize) { ApplyBatch(); }
        }

        if (mutations.Count != 0) { ApplyBatch(); }

        return changed;
    }

    private async ValueTask<long> UndoAsync(TransactionSequence writer, UndoLedger entries, CancellationToken cancellationToken)
    {
        await _applyGate.WaitAsync(cancellationToken, "Undo", unchecked((long)writer.Value), drain: true).ConfigureAwait(false);
        TransactionCheckpointInterlock.Ownership? ownership = null;
        try
        {
            ownership = _applyGate.MarkOwnership();
            return await UndoSuffixAsync(writer, entries, 0, null, partial: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { _applyGate.Release(); }
            finally { ownership?.Dispose(); }
        }
    }

    // Both paths preserve the combined reverse order. A failed savepoint keeps
    // exactly its uncommitted suffix. Whole abort retains the complete stream for
    // stamp-verified retry until every physical bracket has committed.
    private async ValueTask<long> UndoSuffixAsync(TransactionSequence writer, UndoLedger entries, long stop,
        HashSet<LedgerEntry>? earlier, bool partial, CancellationToken cancellationToken)
    {
        long removed = 0;
        for (var end = entries.End; end.Position > stop;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = entries.Previous(end);
            if (entries.KindAt(start.Position) == LedgerEntryKind.Memory)
            {
                entries.Read(start.Position).Index!.StatementRolledBack();
                end = start;
            }
            else
            {
                using var bracket = _storage.BeginTransaction("Undo", unchecked((long)writer.Value));
                for (int count = 0; end.Position > stop && count < mutationBatchSize; count++)
                {
                    start = entries.Previous(end);
                    if (entries.KindAt(start.Position) == LedgerEntryKind.Memory) { break; }
                    end = start;
                    var entry = entries.Read(start.Position);
                    // A repeated same-writer delete must preserve its pre-marker tombstone.
                    if (earlier is not null && UndoLedger.IsTombstone(entry.Kind) && earlier.Contains(entry)) { continue; }
                    removed += await UndoEntryAsync(writer, entry, bracket, cancellationToken).ConfigureAwait(false);
                }
                if (partial) { UndoBatchApplied?.Invoke(); }
                bracket.Commit(awaitDurability: false);
            }
            if (partial) { entries.Truncate(end); }
        }
        return removed;
    }

    private async ValueTask<long> UndoEntryAsync(TransactionSequence writer, LedgerEntry entry,
        StorageTransaction bracket, CancellationToken cancellationToken)
    {
        long removed = 0;
        // Index references belong to the index adapter and need not be row locations.
        var (pageId, slotIndex) = entry.Kind is LedgerEntryKind.Created or LedgerEntryKind.Tombstoned
            ? _records.UnpackLocation(entry.Location) : default;

        switch (entry.Kind)
        {
            case LedgerEntryKind.Created:
                if (TryReadStamps(pageId, slotIndex, entry.OwnerId, out var createdWriter, out _, out _) && createdWriter == writer)
                {
                    _records.Delete(bracket, pageId, slotIndex);
                    removed++;
                }

                break;

            case LedgerEntryKind.Tombstoned:
                if (TryReadStamps(pageId, slotIndex, entry.OwnerId, out _, out var deleter, out var record) && deleter == writer)
                {
                    _records.Update(bracket, pageId, slotIndex, RecordVersionStamp.WithoutDeleter(record.Span));
                    removed++;
                }

                break;

            case LedgerEntryKind.IndexEntryCreated:
                // Physical erase of the aborted insert's entry: both index
                // ops verify the recorded stamp before acting, so a stale
                // ledger entry is a no-op, never a misdelete.
                await entry.Index!.EraseAsync(bracket, entry.Key, entry.Location, writer, cancellationToken).ConfigureAwait(false);
                removed++;
                break;

            case LedgerEntryKind.IndexEntryTombstoned:
                await entry.Index!.ClearDeleterAsync(bracket, entry.Key, entry.Location, writer, cancellationToken).ConfigureAwait(false);
                removed++;
                break;
        }
        return removed;
    }

    // One statement or control of a writer runs at a time, so its ledger needs no monitor. A
    // write to the temporary files then stops no other transaction's commit or savepoint.
    private void Record(TransactionSequence writer, LedgerEntry entry)
    {
        UndoLedger? entries;
        lock (_sync)
        {
            if (!_ledger.TryGetValue(writer.Value, out entries))
            {
                entries = new UndoLedger(LedgerBudget);
                _ledger[writer.Value] = entries;
            }
        }

        if (_statementWriter == writer) { _statementStart ??= entries.End; }
        entries.Append(entry);
    }

    /// <summary>
    /// Reads the stamps of the version a ledger or prunable entry names, when the location still
    /// holds a record. A reclaimed location reads as nothing to do: a failed statement's bracket
    /// rollback restored a pre-image without the slot (reverting the very insert the entry
    /// recorded), an earlier pass deleted the slot, or the emptied page was freed and perhaps
    /// reallocated. Storage checks the owner before copying a slot. The caller's
    /// stamp checks still reject another writer at the same owner's location.
    /// </summary>
    /// <exception cref="StorageCorruptionException">
    /// The version's page failed its checksum or is malformed. The undo or prune fails instead of
    /// treating the version as gone (#1342): an undo that skipped it would release an aborted writer
    /// whose stamps are still on the page, and once the page read again every snapshot would admit
    /// them as committed. The failure requeues the writer for the purge worker's retry; a prune
    /// keeps that candidate, reclaims the others and then fails the pass.
    /// </exception>
    /// <exception cref="StorageIOException">The version's page could not be read; handled as a failed checksum is.</exception>
    private bool TryReadStamps(PageId pageId, int slotIndex, ulong ownerId, out TransactionSequence writer, out TransactionSequence deleter,
        out ReadOnlyMemory<byte> record)
    {
        writer = default;
        deleter = default;

        if (!_storage.TryReadRecord(pageId, slotIndex, ownerId, out record))
        {
            return false;
        }

        if (record.Length < RecordVersionStamp.HeaderSize)
        {
            throw ShortRecord(pageId, slotIndex, record.Length);
        }

        (writer, deleter) = RecordVersionStamp.ReadStamps(record.Span);
        return true;
    }

    private static StorageCorruptionException ShortRecord(PageId pageId, int slotIndex, int length)
        => new(pageId, slotIndex, string.Format(System.Globalization.CultureInfo.CurrentCulture,
            ErrorMessages.VersionRecordTooShort, length, RecordVersionStamp.HeaderSize));

    private sealed class TombstoneComparer : IEqualityComparer<LedgerEntry>
    {
        internal static readonly TombstoneComparer Instance = new();

        public bool Equals(LedgerEntry left, LedgerEntry right)
            => left.Kind == right.Kind && left.OwnerId == right.OwnerId && left.Location == right.Location && Equals(left.Index, right.Index)
                && left.Key.Span.SequenceEqual(right.Key.Span);

        public int GetHashCode(LedgerEntry entry)
        {
            var hash = new HashCode();
            hash.Add(entry.Kind);
            hash.Add(entry.OwnerId);
            hash.Add(entry.Location);
            hash.Add(entry.Index);
            hash.AddBytes(entry.Key.Span);
            return hash.ToHashCode();
        }

        // For the filter, which can hold more members than 32 bits tell apart.
        internal static ulong GetLongHashCode(LedgerEntry entry) => (ulong)(uint)Instance.GetHashCode(entry) << 32 ^ entry.Location;
    }

    [System.Diagnostics.DebuggerDisplay("UndoScopes")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(UndoScopes.DebugView))]
    private sealed class UndoScopes
    {
        internal List<TransactionUndoMarker> Markers { get; } = new();
        internal TransactionUndoMarker? Pending { get; set; }
        internal HashSet<LedgerEntry>? EarlierTombstones { get; set; }

        private sealed class DebugView
        {
            public DebugView(UndoScopes scopes) { _ = scopes; }
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Transactions.RecordSpaceVersionStore value)
        {
            _ = value;
        }
    }
}
