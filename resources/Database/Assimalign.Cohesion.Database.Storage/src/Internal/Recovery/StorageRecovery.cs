using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Assimalign.Cohesion.Database.Storage.Internal;

using Assimalign.Cohesion.Database.Storage.Units;

/// <summary>
/// Startup recovery (storage format 5): ordered, redo-only replay of the journal from the
/// last checkpoint onto the data stream, so the file reflects exactly the committed transaction
/// history.
/// </summary>
/// <remarks>
/// <para>
/// <b>What each page record means.</b> A <see cref="JournalRecordType.FullPageImage"/> is the page
/// as it stood before a transaction's first change to it since the checkpoint: committed content,
/// restored unconditionally whatever became of the transaction that journaled it. A
/// <see cref="JournalRecordType.PageDelta"/> or <see cref="JournalRecordType.CommittedPageImage"/>
/// is a committed transaction's change, appended at its commit, and applies only when that
/// transaction's commit record is in the journal. Records apply in LSN order, which is file order.
/// </para>
/// <para>
/// <b>Why that is complete (invariant P, Storage DESIGN.md "Recovery replay rules").</b> Every page
/// whose LSN is above the last checkpoint's has a full page image in the journal at or after the
/// checkpoint, at or below the page's LSN, so every page a transaction changed since the checkpoint
/// starts from an image here and never from the data file. An uncommitted transaction's stolen
/// bytes on disk are overwritten by the image and the committed changes after it; a page whose
/// write a crash tore is rebuilt the same way. There is no undo pass: rollback is in memory, and a
/// transaction without a commit record has no change recovery applies.
/// </para>
/// <para>
/// <b>Base-LSN chaining.</b> A delta or committed image names the LSN of the record it follows,
/// and recovery applies it only to a page that carries exactly that LSN; anything else is a gap in
/// the page's chain (a lost record, a page changed outside a storage transaction) and fails the open
/// with <see cref="StorageCorruptionException"/> rather than rebuilding a wrong page. So does a
/// committed change with no image before it. Each rebuilt page is written with the LSN of the last
/// record applied to it, which is the base the next transaction's delta names, so a second recovery
/// over a journal that grew after the first one (an engine's open-time scrub runs before its
/// checkpoint) chains through the same LSNs. The page LSN is no longer compared with a target to
/// skip a page: a stolen uncommitted write carries the LSN of the last committed record before it,
/// so the LSN on disk does not identify its content.
/// </para>
/// <para>
/// <b>Memory.</b> Initialization classifies committed transactions and plans each page while verifying
/// frames. A bounded buffer can also rebuild pages in file order during that scan. Once the
/// plan confirms every applied change, adjacent pages can be written together. A second range
/// reuses the buffer with a streaming replay. If these checks fail, ordered replay uses a bounded
/// cache, writing the least recently used page early and verifying its checksum and LSN on
/// reload. Memory follows page and writer identities plus the cache capacity.
/// </para>
/// <para>
/// A page past the end of the data file that only images of uncommitted transactions describe is
/// not written: its extension never reached the file, so nothing was stolen there.
/// </para>
/// <para>
/// The pages of both complete, verified checkpoint anchor chains are never replayed onto.
/// Their contents are written outside the journal while no transaction can touch them. A journal
/// image is their initialization header or from an earlier life of the page, which ended with the free
/// that returned it to the allocator. A header write makes the journal durable through that free's
/// commit record before it writes the chain page (the chain page's LSN makes the buffer pool's
/// write-ahead gate enforce the same order), so the free is committed in the journal recovery reads,
/// and replaying the page's earlier life would destroy the anchor that open has just read.
/// </para>
/// <para>
/// Page 0 is never replayed onto either: it is the file header, written outside the journal and
/// never through a transaction, so a page-0 record in the journal can only be damage, and applying
/// it would roll both header slots back.
/// </para>
/// <para>
/// PostgreSQL restores a full-page image whenever its <c>BKPIMAGE_APPLY</c> flag is set, whatever
/// the page's LSN, and applies a record's own changes only to a page whose LSN is below the record's
/// (<c>XLogReadBufferForRedoExtended</c>, <c>src/backend/access/transam/xlogutils.c:395-447</c>).
/// Its images are post-images of logged changes and it needs no commit gate, because it never undoes
/// a page; Cohesion's images are pre-images and its changes are commit-gated, which is what lets an
/// uncommitted bracket's stolen writes vanish without an undo record.
/// </para>
/// </remarks>
internal static class StorageRecovery
{
    /// <summary>
    /// Runs recovery.
    /// </summary>
    /// <param name="data">The data stream to replay onto.</param>
    /// <param name="journal">The journal to replay.</param>
    /// <param name="forceDurable">Whether to sync the journal before replay writes and the data file afterwards.</param>
    /// <param name="protectedPages">Pages that hold either live checkpoint anchor chain; never replayed onto.</param>
    /// <param name="cacheCapacity">The most pages the replay holds in memory at once.</param>
    /// <param name="cancellationToken">Observed between records and pages.</param>
    /// <param name="staged">Candidate pages built during this journal's initialization, if available.</param>
    /// <returns>What recovery found and did.</returns>
    /// <exception cref="StorageCorruptionException">A page's chain of records has a gap, or a record does not decode.</exception>
    /// <exception cref="StorageOfflineException">The journal could not be made durable before replay.</exception>
    internal static StorageRecoveryResult Run(
        StorageStream data,
        StorageJournal journal,
        bool forceDurable,
        IReadOnlySet<long>? protectedPages = null,
        int cacheCapacity = Storage.DefaultBufferPoolCapacity,
        CancellationToken cancellationToken = default,
        StorageRecoveryBuffer? staged = null)
    {
        var plan = GetPlan(journal, data.Length, protectedPages, cancellationToken);
        Write(data, journal, plan, forceDurable, cacheCapacity, cancellationToken, staged);
        return plan.ToResult();
    }

    // Planning was fused into initialization and is consumed here. It copies the page identities before
    // it applies the recovery-specific exclusions of protected pages and of the file length.
    internal static StorageRecoveryPlan GetPlan(StorageJournal journal, long dataLength, IReadOnlySet<long>? protectedPages,
        CancellationToken cancellationToken)
    {
        var analysis = journal.ReadRecoveryAnalysis(cancellationToken, out var replayToken);
        return new(analysis, GetPlans(analysis, dataLength, protectedPages, cancellationToken), replayToken);
    }

    // The part of recovery that changes the data file. Nothing before it does.
    internal static void Write(StorageStream data, StorageJournal journal, StorageRecoveryPlan plan, bool forceDurable,
        int cacheCapacity, CancellationToken cancellationToken, StorageRecoveryBuffer? staged)
    {
        var (analysis, plans, replayToken) = plan;
        if (plans.Count == 0) { return; }

        // A process crash may leave verified frames only in the operating system's cache.
        // They must survive a power failure as soon as either replay path writes a page.
        if (forceDurable)
        {
            journal.Flush(forceDurable: true);
        }

        bool written = staged?.TryWrite(data, journal, analysis, replayToken, plans, cancellationToken) == true;
        staged?.Dispose();
        if (!written)
        {
            Replay(data, journal, replayToken, plans, analysis.Committed, cacheCapacity, cancellationToken);
        }
        data.Flush(durable: forceDurable);
    }

    private static void Replay(StorageStream data, StorageJournal journal, object replayToken,
        Dictionary<long, StorageRecoveryPagePlan> plans, IReadOnlySet<long> committed, int cacheCapacity,
        CancellationToken cancellationToken)
    {
        var cache = new RedoCache(data, Math.Max(1, cacheCapacity));
        var imaged = new HashSet<long>();
        foreach (var record in journal.ReadRecoveryRecords(replayToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsPageRecord(record.Type) || !plans.TryGetValue((long)record.PageId, out var plan))
            {
                continue;
            }

            long pageId = (long)record.PageId;
            if (!ShouldApply(record, committed)) { continue; }
            bool hasImage = imaged.Contains(pageId);
            if (record.Type != JournalRecordType.FullPageImage && !hasImage)
            {
                // Validate before Take can evict and write another page on a corrupt chain.
                Apply(record, Array.Empty<byte>(), imaged: false);
            }
            byte[] page = record.Type == JournalRecordType.FullPageImage ? cache.Take(pageId) : cache.Get(pageId);
            Apply(record, page, hasImage);
            imaged.Add(pageId);

            if (record.Lsn == plan.LastLsn)
            {
                cache.Retire(pageId);
            }
        }

        cache.WriteAll();
    }

    /// <summary>
    /// Gets whether a record type describes a page (storage format 5).
    /// </summary>
    internal static bool IsPageRecord(JournalRecordType type)
        => StorageRecoveryJournal.IsPageRecord(type);

    internal static Dictionary<long, StorageRecoveryPagePlan> GetPlans(
        StorageRecoveryAnalysis analysis, long originalLength, IReadOnlySet<long>? protectedPages,
        CancellationToken cancellationToken)
    {
        var plans = new Dictionary<long, StorageRecoveryPagePlan>();
        foreach (var (pageId, plan) in analysis.Pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (protectedPages?.Contains(pageId) != true && (plan.Committed || (pageId + 1) * Page.Size <= originalLength))
            {
                plans.Add(pageId, plan);
            }
        }
        return plans;
    }

    internal static bool ShouldApply(JournalRecord record, IReadOnlySet<long> committed)
        => record.Type == JournalRecordType.FullPageImage || committed.Contains(record.TransactionSequence);

    // The physical replay and the read-only recovered view use exactly the same decoder,
    // base-LSN checks and LSN stamping. Neither trusts stolen or torn data-file bytes.
    internal static void Apply(JournalRecord record, Span<byte> page, bool imaged)
        => TryApply(record, page, imaged, provisional: false);

    // A speculative change might lack a commit. Leave diagnosis to ordered, commit-gated
    // replay so a malformed but inapplicable record can never cause a refusal.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryApply(in JournalRecord record, Span<byte> page, bool imaged, bool provisional)
    {
        var payload = record.Payload.Span;
        string? problem;
        if (record.Type == JournalRecordType.FullPageImage)
        {
            problem = PageImageCodec.TryApplyImage(payload, page);
        }
        else
        {
            if (!imaged)
            {
                if (provisional) { return false; }
                throw new StorageCorruptionException(record.PageId,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageRecoveryRunFailure,
                        (long)record.PageId, Describe(record.Type), record.Lsn));
            }
            if (payload.Length < PageImageCodec.BaseLsnSize)
            {
                if (provisional) { return false; }
                throw Malformed(record, "it is shorter than its base LSN");
            }
            long baseLsn = BinaryPrimitives.ReadInt64LittleEndian(payload);
            long pageLsn = BinaryPrimitives.ReadInt64LittleEndian(page[Page.LsnFieldOffset..]);
            if (pageLsn != baseLsn)
            {
                if (provisional) { return false; }
                throw new StorageCorruptionException(record.PageId,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageRecoveryRunFailure2,
                        (long)record.PageId, Describe(record.Type), record.Lsn, baseLsn, pageLsn));
            }
            var runs = payload[PageImageCodec.BaseLsnSize..];
            problem = record.Type == JournalRecordType.PageDelta
                ? PageImageCodec.TryApplyRuns(runs, page) : PageImageCodec.TryApplyImage(runs, page);
        }
        if (problem is not null)
        {
            if (provisional) { return false; }
            throw Malformed(record, problem);
        }
        BinaryPrimitives.WriteInt64LittleEndian(page[Page.LsnFieldOffset..], record.Lsn);
        return true;
    }

    private static string Describe(JournalRecordType type) => type switch
    {
        JournalRecordType.FullPageImage => "full page image",
        JournalRecordType.PageDelta => "page delta",
        _ => "committed page image",
    };

    private static StorageCorruptionException Malformed(JournalRecord record, string problem)
        => new(
            record.PageId,
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageRecoveryMalformedFailure, Describe(record.Type), (long)record.PageId, record.Lsn, problem));

    /// <summary>
    /// The pages the replay is rebuilding, at most a capacity of them in memory: a page enters with
    /// its first image and leaves when its last record is applied (<see cref="Retire"/>), written to
    /// the data stream with a fresh checksum. Past the capacity the least recently used page is
    /// written early and read back, verified, when its next record needs it.
    /// </summary>
    [global::System.Diagnostics.DebuggerDisplay("RedoCache")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.Internal.StorageRecovery.RedoCache.DebugView))]
    private sealed class RedoCache
    {
        private readonly StorageStream _data;
        private readonly int _capacity;
        private readonly Dictionary<long, LinkedListNode<(long PageId, byte[] Buffer)>> _entries = new();
        private readonly LinkedList<(long PageId, byte[] Buffer)> _order = new();
        private readonly Stack<byte[]> _free = new();

        internal RedoCache(StorageStream data, int capacity)
        {
            _data = data;
            _capacity = capacity;
        }

        /// <summary>
        /// Returns the page's buffer for a full page image to overwrite, without reading the page.
        /// </summary>
        internal byte[] Take(long pageId)
        {
            if (_entries.TryGetValue(pageId, out var node))
            {
                Touch(node);
                return node.Value.Buffer;
            }

            return Add(pageId).Buffer;
        }

        /// <summary>
        /// Returns the page as the replay left it: cached, or read back from the data stream, where
        /// the replay wrote it when it was evicted.
        /// </summary>
        internal byte[] Get(long pageId)
        {
            if (_entries.TryGetValue(pageId, out var node))
            {
                Touch(node);
                return node.Value.Buffer;
            }

            var entry = Add(pageId);
            _data.ReadPage((PageId)pageId, entry.Buffer);
            PageChecksum.Verify(entry.Buffer, (PageId)pageId);
            return entry.Buffer;
        }

        /// <summary>
        /// Writes the page and drops it from the cache: its last record was applied.
        /// </summary>
        internal void Retire(long pageId)
        {
            if (_entries.Remove(pageId, out var node))
            {
                _order.Remove(node);
                Write(node.Value.PageId, node.Value.Buffer);
                _free.Push(node.Value.Buffer);
            }
        }

        /// <summary>
        /// Writes every page still cached.
        /// </summary>
        internal void WriteAll()
        {
            foreach (var (pageId, buffer) in _order)
            {
                Write(pageId, buffer);
            }

            _order.Clear();
            _entries.Clear();
        }

        private (long PageId, byte[] Buffer) Add(long pageId)
        {
            if (_entries.Count >= _capacity && _order.First is { } oldest)
            {
                _order.RemoveFirst();
                _entries.Remove(oldest.Value.PageId);
                Write(oldest.Value.PageId, oldest.Value.Buffer);
                _free.Push(oldest.Value.Buffer);
            }

            var buffer = _free.Count > 0 ? _free.Pop() : new byte[Page.Size];
            Array.Clear(buffer);
            var node = _order.AddLast((pageId, buffer));
            _entries[pageId] = node;
            return node.Value;
        }

        private void Touch(LinkedListNode<(long PageId, byte[] Buffer)> node)
        {
            _order.Remove(node);
            _order.AddLast(node);
        }

        private void Write(long pageId, byte[] buffer)
        {
            PageChecksum.Stamp(buffer);
            _data.WritePage((PageId)pageId, buffer);
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Storage.Internal.StorageRecovery.RedoCache value)
            {
                _ = value;
            }
        }
    }
}

