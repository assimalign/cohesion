using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Storage.Internal;

using Assimalign.Cohesion.Database.Storage.Units;
using PageRecord = (JournalRecordType Type, StorageJournalLocation Location);

/// <summary>
/// The storage's debug consistency check (#1253), PostgreSQL's <c>wal_consistency_checking</c>
/// moved into the writing process: it replays every page record the storage journals onto a
/// shadow copy of the page, exactly as recovery would, and compares the shadow with the page in
/// the buffer pool wherever the two must agree. Off unless the
/// <c>COHESION_STORAGE_CONSISTENCY_CHECKS</c> environment variable is <c>1</c> or <c>true</c>, or a
/// test turns it on. The check keeps a bounded cache of shadows and replays evicted pages
/// from the journal. A checkpoint still checks every tracked page.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it proves.</b> Recovery rebuilds a page from its full page image and the committed
/// deltas after it, and a delta encodes only what changed since the pre-image its transaction
/// captured. The two agree only when nothing changes a page between its records except a storage
/// transaction that touched it. A change made outside one (a write through a pinned handle with
/// no transaction, a page the storage itself rewrites without journaling) is invisible to every
/// later delta and would be lost, or would corrupt the page, at the next recovery. The check
/// catches it at the first moment it can:
/// </para>
/// <list type="bullet">
/// <item><description>
/// On a page with a record since the redo point (it has a shadow): when the next transaction
/// touches the page without imaging it, its pre-image must equal the shadow; after every commit
/// and rollback the page must equal its replayed shadow; a checkpoint compares every shadow with
/// its page before the truncation discards the records they were built from.
/// </description></item>
/// <item><description>
/// On a page with no record since the redo point (its LSN is at or below it): only a transaction's
/// touch can change such a page, and that touch first journals an image and stamps the page above
/// the redo point. So a page at or below the redo point must be clean: a write-back of one is
/// refused (a checkpoint would otherwise write the change to the data file, where nothing in the
/// journal describes it), and the touch that images one compares the pool's copy with the data
/// file's first (the image would otherwise carry the change as if it were committed).
/// </description></item>
/// </list>
/// <para>
/// Pages the storage writes outside the journal on purpose — allocation's clear (an allocating
/// transaction images the page at its touch; this also covers a new file set's first page and
/// the page manager's raw <c>AllocatePage</c>), the checkpoint anchor pages, the page manager's raw
/// <c>FreePage</c> — are reported through <see cref="Forget"/> and exempt from the second audit
/// until the next checkpoint has written them. A change never marked dirty to a page that is
/// neither touched nor written back again escapes both audits: neither the data file nor the
/// journal ever holds it.
/// </para>
/// <para>
/// <b>Lazy shadows.</b> A page above the redo point whose image this process did not journal (an
/// open that recovered it, then deferred its checkpoint for the engine's scrub) gets its shadow by
/// replaying its records from the journal itself, which also checks invariant P: such a page must
/// have a full page image in the journal.
/// </para>
/// <para>
/// PostgreSQL logs a full-page image with every record of a resource manager under
/// <c>wal_consistency_checking</c> (<c>XLogRecordAssemble</c>,
/// <c>src/backend/access/transam/xloginsert.c:653-654, 717-720</c>) and, after replaying the record,
/// compares the replayed page with that image (<c>verifyBackupPageConsistency</c>,
/// <c>src/backend/access/transam/xlogrecovery.c:2452-2551</c>), failing with "inconsistent page
/// found".
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("StorageConsistencyCheck")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.Internal.StorageConsistencyCheck.DebugView))]
internal sealed class StorageConsistencyCheck
{
    /// <summary>
    /// The environment variable that turns the check on for every storage of the process.
    /// </summary>
    internal const string EnvironmentVariable = "COHESION_STORAGE_CONSISTENCY_CHECKS";

    // Only committed shadows enter the LRU. Pending results pin at most limit - 1
    // buffers so even a single large commit can always check its next record.
    private readonly object _sync = new();
    private readonly Dictionary<long, LinkedListNode<(long PageId, byte[] Shadow)>> _shadows = new();
    private readonly LinkedList<(long PageId, byte[] Shadow)> _lru = new();
    private readonly Dictionary<long, List<(long PageId, PageRecord Record, byte[]? Shadow)>> _pending = new();
    private int _pinned;
    private byte[]? _scratch;
    private int _shadowLimit = 128;

    // Keys are the checkpoint's comparison set. Index short chains so streaming a
    // file does not scan the entire journal once per page. A null value requires
    // the general replay, including when the image predates this check.
    private const int maximumIndexedRecords = 8;
    private readonly Dictionary<long, List<PageRecord>?> _records = new();

    // The pages written outside the journal on purpose since every page was last written back
    // (see Forget): exempt from the audits of pages at or below the redo point.
    private readonly HashSet<long> _unjournaled = new();
    private readonly StorageJournal _journal;
    private long _checks;

    internal StorageConsistencyCheck(StorageJournal journal)
    {
        _journal = journal;
    }

    /// <summary>
    /// Gets whether the environment asks for the check.
    /// </summary>
    internal static bool RequestedByEnvironment { get; } =
        Environment.GetEnvironmentVariable(EnvironmentVariable) is { } value
        && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Gets the number of comparisons made so far (tests).
    /// </summary>
    internal long Checks
    {
        get
        {
            lock (_sync)
            {
                return _checks;
            }
        }
    }

    /// <summary>
    /// Gets the number of pages with a shadow (tests).
    /// </summary>
    internal int ShadowCount
    {
        get
        {
            lock (_sync)
            {
                return _shadows.Count + _pinned;
            }
        }
    }

    // Tests set the limit before the first touch.
    internal int ShadowLimit
    {
        get => _shadowLimit;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _shadowLimit = value;
        }
    }

    // Tests measure the peak including the comparison in progress, and can
    // inject a change after encoding a delta or restoring a pre-image.
    internal int PeakShadowCount { get; private set; }
    internal long Rebuilds { get; private set; }
    internal Action<long>? Rebuilding { get; set; }

    internal bool IsCached(long pageId)
    {
        lock (_sync)
        {
            return _shadows.ContainsKey(pageId);
        }
    }

    /// <summary>
    /// Replays a full page image. Even a spill or a reallocation starts a new chain.
    /// </summary>
    internal void ImageJournaled(long pageId, in StorageJournalLocation location, ReadOnlySpan<byte> runs)
    {
        lock (_sync)
        {
            byte[] shadow = Remove(pageId) ?? TakeBuffer();
            Apply(pageId, location.Lsn, JournalRecordType.FullPageImage, runs, shadow);
            _records[pageId] = new List<PageRecord>(3) { (JournalRecordType.FullPageImage, location) };
            Cache(pageId, shadow);
        }
    }

    /// <summary>
    /// The audit: a transaction touches a page above the redo point without imaging it, so its
    /// pre-image is the base of the page's next delta and must equal what recovery rebuilds.
    /// </summary>
    /// <param name="pageId">The page.</param>
    /// <param name="page">The page as the transaction found it.</param>
    internal void CheckUnimagedTouch(long pageId, ReadOnlySpan<byte> page)
    {
        CompareShadow(pageId, page, compareLsn: true, ErrorMessages.ConsistencyTouchDifference);
    }

    /// <summary>
    /// The audit of a touch that images a page at or below the redo point: the image carries the
    /// page as the pool holds it, and nothing but a storage transaction's touch may have changed
    /// it since the last checkpoint wrote it, so the pool's copy must equal the data file's.
    /// </summary>
    /// <param name="pageId">The page.</param>
    /// <param name="page">The page as the transaction found it.</param>
    /// <param name="readStored">Reads the data file's copy of a page; false when the file does not reach it.</param>
    internal void CheckImagingTouch(long pageId, ReadOnlySpan<byte> page, Func<long, byte[], bool> readStored)
    {
        lock (_sync)
        {
            if (_unjournaled.Contains(pageId))
            {
                return;
            }
        }

        var stored = new byte[Page.Size];
        if (readStored(pageId, stored))
        {
            Compare(
                pageId,
                stored,
                page,
                compareLsn: true,
                "was changed outside a storage transaction since the last checkpoint, and the full page image this touch journals would carry the change as committed content",
                reference: "the data file holds");
        }
    }

    /// <summary>
    /// The audit of a write-back: a page at or below the redo point has no journal record since
    /// the last checkpoint, which wrote it, and a storage transaction's touch stamps a page above
    /// the redo point before it changes it. So a dirty page at or below it was changed outside a
    /// storage transaction, and writing it back would put a change no record describes into the
    /// data file.
    /// </summary>
    /// <param name="pageId">The page being written back.</param>
    /// <param name="pageLsn">The LSN of the copy being written.</param>
    /// <param name="redoLsn">The storage's redo point.</param>
    internal void CheckWriteBack(long pageId, long pageLsn, long redoLsn)
    {
        if (pageLsn > redoLsn)
        {
            return;
        }

        lock (_sync)
        {
            _checks++;
            if (_unjournaled.Contains(pageId))
            {
                return;
            }
        }

        throw Inconsistent(
            pageId,
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConsistencyCheckCheckWriteBackFailure, pageLsn, redoLsn));
    }

    /// <summary>
    /// Every page was just written back (a new storage's first flush): pages written outside the
    /// journal before now are on the data file, so they leave the exemption.
    /// </summary>
    internal void AllWrittenBack()
    {
        lock (_sync)
        {
            _unjournaled.Clear();
        }
    }

    /// <summary>
    /// Checks the proposed change before the page is stamped. The committed base
    /// is reproducible, so its buffer can serve as the comparison scratch. Only the
    /// commit record can publish the result. Rollback can still rebuild the base.
    /// </summary>
    internal void CommitRecordJournaled(
        long sequence,
        long pageId,
        JournalRecordType type,
        in StorageJournalLocation location,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> page)
    {
        lock (_sync)
        {
            byte[] shadow = GetOrRebuild(pageId, page);
            Remove(pageId);
            long lsn = location.Lsn;
            long baseLsn = BinaryPrimitives.ReadInt64LittleEndian(payload);
            long shadowLsn = BinaryPrimitives.ReadInt64LittleEndian(shadow.AsSpan(Page.LsnFieldOffset));
            if (baseLsn != shadowLsn)
            {
                throw Inconsistent(pageId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CheckCommitRecordJournaledFailure, type, lsn, baseLsn, shadowLsn));
            }

            Apply(pageId, lsn, type, payload[PageImageCodec.BaseLsnSize..], shadow);
            Compare(pageId, shadow, page, compareLsn: false, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConsistencyCommitDifference, type, lsn));

            if (!_pending.TryGetValue(sequence, out var pages))
            {
                pages = new();
                _pending.Add(sequence, pages);
            }

            // The frame location is sufficient to publish even if every available
            // pin is taken. Never evict a pinned result to admit another one.
            bool pin = _pinned < _shadowLimit - 1;
            pages.Add((pageId, (type, location), pin ? shadow : null));
            if (pin) { _pinned++; }
            else { _scratch = shadow; }
        }
    }

    internal void CommitRecordAppended(long sequence)
    {
        lock (_sync)
        {
            if (!_pending.Remove(sequence, out var pages)) { return; }
            foreach (var (pageId, record, shadow) in pages)
            {
                if (_records[pageId] is { } chain)
                {
                    if (chain.Count == maximumIndexedRecords) { _records[pageId] = null; }
                    else { chain.Add(record); }
                }

                if (shadow is not null)
                {
                    _pinned--;
                    Cache(pageId, shadow);
                }
            }
        }
    }

    internal void Abandon(long sequence)
    {
        lock (_sync)
        {
            if (!_pending.Remove(sequence, out var pages)) { return; }
            foreach (var change in pages)
            {
                if (change.Shadow is not null) { _pinned--; }
            }
        }
    }

    /// <summary>
    /// A committed transaction touched the page and left it unchanged, so it journaled nothing for
    /// it: the page must still equal its shadow.
    /// </summary>
    internal void CommittedUnchanged(long pageId, ReadOnlySpan<byte> page)
    {
        CompareShadow(pageId, page, compareLsn: false, ErrorMessages.ConsistencyUnchangedDifference);
    }

    /// <summary>
    /// A rollback restored the page from its pre-image, keeping the LSN of the page's last record:
    /// it must equal its shadow again.
    /// </summary>
    internal void RolledBack(long pageId, ReadOnlySpan<byte> page)
    {
        CompareShadow(pageId, page, compareLsn: true, ErrorMessages.ConsistencyRollbackDifference);
    }

    /// <summary>
    /// The storage wrote the page outside the journal on purpose — allocation's clear, a checkpoint
    /// anchor page (which recovery never replays onto), the page manager's raw free: its shadow no
    /// longer describes it, and it is exempt from the audits of pages at or below the redo point
    /// until the next checkpoint writes it. An allocating transaction images the page at its touch;
    /// any other transaction to touch it later finds it allocated afresh, with LSN zero, and images it.
    /// </summary>
    internal void Forget(long pageId)
    {
        lock (_sync)
        {
            Remove(pageId);
            _records.Remove(pageId);
            _unjournaled.Add(pageId);
        }
    }

    /// <summary>
    /// A checkpoint wrote every page back and is about to truncate the journal: every shadow is
    /// compared with its page, then all are dropped, since every page is imaged again after the
    /// checkpoint, and the pages written outside the journal leave the exemption, since the data
    /// file now holds them.
    /// </summary>
    /// <param name="readPage">Reads a page as the storage holds it now: from the buffer pool, or the data file.</param>
    internal void Checkpointing(Action<long, byte[]> readPage)
    {
        // The storage excludes brackets through truncation. Read from the pool
        // without holding the check's lock, just as on an imaging touch.
        long[] pages;
        lock (_sync)
        {
            pages = [.. _records.Keys];
        }

        try
        {
            var page = new byte[Page.Size];
            foreach (long pageId in pages)
            {
                readPage(pageId, page);
                CompareShadow(pageId, page, compareLsn: false, ErrorMessages.ConsistencyCheckpointDifference);
            }
        }
        finally
        {
            lock (_sync)
            {
                _records.Clear();
                _shadows.Clear();
                _lru.Clear();
                _scratch = null;
                _unjournaled.Clear();
            }
        }
    }

    private void CompareShadow(long pageId, ReadOnlySpan<byte> page, bool compareLsn, string what)
    {
        lock (_sync)
        {
            Compare(pageId, GetOrRebuild(pageId, page), page, compareLsn, what);
        }
    }

    // All uses of a cache buffer, including the comparison, hold _sync.
    private byte[] GetOrRebuild(long pageId, ReadOnlySpan<byte> page)
    {
        if (_shadows.TryGetValue(pageId, out var node))
        {
            _lru.Remove(node);
            _lru.AddLast(node);
            return node.Value.Shadow;
        }

        Rebuilding?.Invoke(pageId);
        byte[] shadow = TakeBuffer();
        if (_records.TryGetValue(pageId, out var chain) && chain is not null)
        {
            try
            {
                ReplayIndexed(pageId, chain, shadow);
            }
            catch (StorageCorruptionException error)
            {
                throw Inconsistent(pageId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConsistencyReplayUnavailable, error.Message), error);
            }
        }
        else
        {
            Rebuild(pageId, BinaryPrimitives.ReadInt64LittleEndian(page[Page.LsnFieldOffset..]), shadow);
            _records.TryAdd(pageId, null);
        }

        Rebuilds++;
        Cache(pageId, shadow);
        return shadow;
    }

    private void Cache(long pageId, byte[] shadow)
        => _shadows.Add(pageId, _lru.AddLast((pageId, shadow)));

    private byte[]? Remove(long pageId)
    {
        if (!_shadows.Remove(pageId, out var node)) { return null; }
        _lru.Remove(node);
        return node.Value.Shadow;
    }

    private byte[] TakeBuffer()
    {
        if (_shadows.Count + _pinned >= _shadowLimit)
        {
            return Remove(_lru.First!.Value.PageId)!;
        }

        PeakShadowCount = Math.Max(PeakShadowCount, _shadows.Count + _pinned + 1);
        if (_scratch is null) { return new byte[Page.Size]; }
        byte[] buffer = _scratch;
        _scratch = null;
        return buffer;
    }

    private void ReplayIndexed(long pageId, List<PageRecord> chain, byte[] shadow)
    {
        byte[] payload = ArrayPool<byte>.Shared.Rent(PageImageCodec.MaximumPayloadLength);
        try
        {
            foreach (var (type, location) in chain)
            {
                int length = _journal.ReadPageRecord(location, payload);
                Replay(pageId, type, location.Lsn, payload.AsSpan(0, length), shadow);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    /// <summary>
    /// Replays the page's records from the journal, as recovery does: its images, and the deltas
    /// and committed images of committed transactions, each on its base LSN.
    /// </summary>
    private void Rebuild(long pageId, long pageLsn, byte[] shadow)
    {
        var committed = new HashSet<long>();
        foreach (var record in _journal.ReadConsistencyRecords())
        {
            if (record.Type == JournalRecordType.CommitTransaction)
            {
                committed.Add(record.TransactionSequence);
            }
        }

        bool imaged = false;
        foreach (var record in _journal.ReadConsistencyRecords())
        {
            if ((long)record.PageId != pageId || !StorageRecovery.IsPageRecord(record.Type)
                || !StorageRecovery.ShouldApply(record, committed))
            {
                continue;
            }

            if (!imaged && record.Type != JournalRecordType.FullPageImage)
            {
                throw Inconsistent(pageId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageConsistencyCheckRebuildFailure, record.Type, record.Lsn));
            }

            Replay(pageId, record.Type, record.Lsn, record.Payload.Span, shadow);
            imaged = true;
        }

        if (!imaged)
        {
            throw Inconsistent(pageId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageConsistencyCheckRebuildFailure3, pageLsn));
        }
    }

    private static void Replay(long pageId, JournalRecordType type, long lsn, ReadOnlySpan<byte> payload, byte[] shadow)
    {
        if (type != JournalRecordType.FullPageImage)
        {
            long baseLsn = BinaryPrimitives.ReadInt64LittleEndian(payload);
            long shadowLsn = BinaryPrimitives.ReadInt64LittleEndian(shadow.AsSpan(Page.LsnFieldOffset));
            if (baseLsn != shadowLsn)
            {
                throw Inconsistent(pageId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageConsistencyCheckRebuildFailure2, type, lsn, baseLsn, shadowLsn));
            }

            payload = payload[PageImageCodec.BaseLsnSize..];
        }
        Apply(pageId, lsn, type, payload, shadow);
    }

    private static void Apply(long pageId, long lsn, JournalRecordType type, ReadOnlySpan<byte> runs, Span<byte> shadow)
    {
        string? problem = type == JournalRecordType.PageDelta
            ? PageImageCodec.TryApplyRuns(runs, shadow)
            : PageImageCodec.TryApplyImage(runs, shadow);
        if (problem is not null)
        {
            throw Inconsistent(pageId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageConsistencyCheckApplyFailure, type, lsn, problem));
        }

        BinaryPrimitives.WriteInt64LittleEndian(shadow[Page.LsnFieldOffset..], lsn);
    }

    private void Compare(
        long pageId,
        ReadOnlySpan<byte> expected,
        ReadOnlySpan<byte> page,
        bool compareLsn,
        string what,
        string reference = "recovery rebuilds")
    {
        lock (_sync)
        {
            _checks++;
        }

        int difference = PageImageCodec.FirstDifference(expected, page);
        if (difference >= 0)
        {
            throw Inconsistent(pageId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageConsistencyCheckCompareFailure, what, difference, page[difference], reference, expected[difference]));
        }

        long expectedLsn = BinaryPrimitives.ReadInt64LittleEndian(expected[Page.LsnFieldOffset..]);
        long pageLsn = BinaryPrimitives.ReadInt64LittleEndian(page[Page.LsnFieldOffset..]);
        if (compareLsn && expectedLsn != pageLsn)
        {
            throw Inconsistent(pageId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageConsistencyCheckCompareFailure2, what, pageLsn, reference, expectedLsn));
        }
    }

    private static InvalidOperationException Inconsistent(long pageId, string detail, Exception? inner = null)
        => new(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConsistencyCheckInconsistentFailure, pageId, detail), inner);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Storage.Internal.StorageConsistencyCheck value)
        {
            _ = value;
        }
    }
}
