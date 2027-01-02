using System;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// The debug consistency check (#1253, PostgreSQL's <c>wal_consistency_checking</c>): every page
/// record the storage journals is replayed onto a shadow of the page, as recovery would, and the
/// shadow is compared with the pooled page after every commit and rollback, at every first touch
/// that journals no image, and at every checkpoint. A page not imaged since the checkpoint has no
/// shadow: the audit of changes made outside a storage transaction refuses its write-back while it
/// is dirty, and compares it with the data file's copy at the touch that images it.
/// </summary>
public sealed class StorageConsistencyCheckTests
{
    [Theory(DisplayName = "Cohesion Test [Storage] - Consistency check: a large bracket and its checkpoint share the shadow limit")]
    [InlineData(1)]
    [InlineData(3)]
    public void ConsistencyCheck_ManyPagesWithoutACheckpoint_ShouldBoundShadowsAndCompareEveryPage(int limit)
    {
        // Arrange
        using var storage = TornStorage.Create(consistencyChecks: true);
        var check = storage.ConsistencyCheck!;
        check.ShadowLimit = limit;

        // Act
        for (int i = 0; i < 4; i++)
        {
            storage.FillPages(12);
        }
        long comparisons = check.Checks;
        long rebuilds = check.Rebuilds;
        storage.Checkpoint();

        // Assert
        check.PeakShadowCount.ShouldBe(limit);
        check.ShadowCount.ShouldBe(0);
        comparisons.ShouldBeGreaterThanOrEqualTo(48);
        (check.Checks - comparisons).ShouldBe(2 * 48); // The live page and the stored page each match replay.
        (check.Rebuilds - rebuilds).ShouldBeGreaterThanOrEqualTo(48 - limit);
        rebuilds.ShouldBeGreaterThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Consistency check: an unchanged touch keeps its shadow ahead of an older one")]
    public void ConsistencyCheck_CacheHit_ShouldEvictTheLeastRecentlyUsedShadow()
    {
        // Arrange
        using var storage = TornStorage.Create(consistencyChecks: true);
        var check = storage.ConsistencyCheck!;
        check.ShadowLimit = 2;
        long first = storage.FillPages(1)[0];
        long second = storage.FillPages(1)[0];

        // Act
        using (var transaction = storage.BeginTransaction())
        {
            storage.OpenPageForWrite(transaction, (PageId)first).Dispose();
            transaction.Commit();
        }
        long third = storage.FillPages(1)[0];

        // Assert
        check.IsCached(first).ShouldBeTrue();
        check.IsCached(second).ShouldBeFalse();
        check.IsCached(third).ShouldBeTrue();
        check.PeakShadowCount.ShouldBe(2);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Consistency check: corrupting an evicted page after the delta or restore fails the comparison")]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void ConsistencyCheck_EvictedPageChangedDuringCompletion_ShouldFailTheCommitOrRollback(bool commit)
    {
        // Arrange a second page so a failed commit also has a pending first record.
        using var storage = TornStorage.Create(consistencyChecks: true);
        var check = storage.ConsistencyCheck!;
        check.ShadowLimit = 2;
        long[] pages = storage.FillPages(2);
        var target = (PageId)pages[1];
        using var pin = storage.PageManager.GetPage(target);
        using var transaction = storage.BeginTransaction();
        storage.Update(transaction, (PageId)pages[0], 0, "one");
        storage.Update(transaction, target, 0, "two");
        storage.FillPages(6, owner: 8);
        check.IsCached(pages[1]).ShouldBeFalse();
        long rebuilds = check.Rebuilds;
        int corruptions = 0;
        check.Rebuilding = id =>
        {
            if (id == pages[1])
            {
                // After the diff was encoded or the restore finished, before the compare.
                pin.Page.Pointer[Page.Size - 100] ^= 0xFF;
                corruptions++;
            }
        };

        // Act: a page that is not what recovery rebuilds takes the storage offline in a rollback,
        // which has no caller left to undo it.
        var failure = commit
            ? Should.Throw<InvalidOperationException>(transaction.Commit)
            : Should.Throw<StorageOfflineException>(transaction.Rollback).InnerException.ShouldBeOfType<InvalidOperationException>();
        check.Rebuilding = null;
        if (commit) { transaction.Rollback(); }

        // Assert
        corruptions.ShouldBe(1);
        transaction.IsActive.ShouldBeFalse();
        storage.IsOffline.ShouldBe(!commit);
        failure.Message.ShouldContain($"page {pages[1]}");
        failure.Message.ShouldContain($"offset {Page.Size - 100}");
        failure.Message.ShouldContain(commit ? "from its PageDelta" : "after its rollback");
        check.Rebuilds.ShouldBeGreaterThan(rebuilds);
        check.PeakShadowCount.ShouldBe(2);
        storage.ReadBytes((PageId)pages[0], 0).Length.ShouldBe(7000);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Consistency check: a changed evicted page fails the next touch or checkpoint")]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(false, 256)]
    public unsafe void ConsistencyCheck_EvictedPageChangedOutsideABracket_ShouldFailTheNextTouchOrCheckpoint(bool checkpoint, int budget)
    {
        // Arrange a chain long enough to require the general journal scan.
        using var storage = TornStorage.Create(consistencyChecks: true);
        var check = storage.ConsistencyCheck!;
        check.ShadowLimit = 2;
        var (pageId, slot) = storage.Insert("row");
        for (int i = 0; i < 10; i++)
        {
            using var update = storage.BeginTransaction();
            storage.Update(update, pageId, slot, $"v{i}");
            update.Commit();
        }
        storage.FillPages(6);
        // At 256 bytes the table pushes even this short row into a spill.
        storage.PreImageBudget = budget;
        long lastLsn = storage.Log.LastLsn;
        check.IsCached((long)pageId).ShouldBeFalse();
        long rebuilds = check.Rebuilds;
        using var pin = storage.PageManager.GetPage(pageId);
        pin.Page.Pointer[Page.Size - 100] ^= 0xFF;
        pin.MarkDirty();

        // Act
        var failure = Should.Throw<InvalidOperationException>(() =>
        {
            if (checkpoint) { storage.Checkpoint(); }
            else
            {
                using var transaction = storage.BeginTransaction();
                storage.Update(transaction, pageId, slot, "x");
            }
        });

        // Assert
        failure.Message.ShouldContain($"page {(long)pageId}");
        failure.Message.ShouldContain($"offset {Page.Size - 100}");
        failure.Message.ShouldContain(checkpoint ? "at the checkpoint" : "changed outside a storage transaction");
        check.Rebuilds.ShouldBeGreaterThan(rebuilds);
        check.PeakShadowCount.ShouldBe(2);
        storage.IsPageWriteLocked(pageId).ShouldBeFalse();
        storage.Log.ReadAll().ShouldNotContain(record => record.Type == JournalRecordType.FullPageImage && record.Lsn > lastLsn);
        pin.Page.Pointer[Page.Size - 100] ^= 0xFF;
        pin.MarkDirty();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Consistency check: a failed drain keeps an evicted page's committed changes available to rollback")]
    public void Rollback_EvictedShadowAfterAFailedDrain_ShouldCompareAgainstBufferedCommits()
    {
        // Arrange a chain longer than the short index. Its changes and commit
        // records are still in the detached buffer when the journal goes offline.
        using var storage = TornStorage.Create(consistencyChecks: true);
        var check = storage.ConsistencyCheck!;
        check.ShadowLimit = 2;
        var (pageId, slot) = storage.Insert("v0");
        for (int i = 1; i <= 9; i++)
        {
            using var update = storage.BeginTransaction();
            storage.Update(update, pageId, slot, $"v{i}");
            update.Commit(awaitDurability: false);
        }

        var transaction = storage.BeginTransaction();
        storage.Update(transaction, pageId, slot, "xx");
        storage.AllocatePageForWrite(transaction, PageType.Index).Dispose();
        storage.AllocatePageForWrite(transaction, PageType.Index).Dispose();
        check.IsCached((long)pageId).ShouldBeFalse();
        storage.JournalFaults.FailWrites = 2; // The speculative fill and the frame write both fail.
        Should.Throw<StorageOfflineException>(() => storage.Log.Flush());
        long comparisons = check.Checks;

        // Act
        Should.Throw<StorageOfflineException>(() => transaction.Rollback());

        // Assert only the advisory rollback append failed.
        transaction.IsActive.ShouldBeFalse();
        (check.Checks - comparisons).ShouldBe(3);
        storage.Read(pageId, slot).ShouldBe("v9");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Consistency check: losing an evicted page's image violates invariant P")]
    public void ConsistencyCheck_EvictedPageWithoutItsJournalImage_ShouldReportInvariantP()
    {
        // Arrange a journal truncated without the storage checkpoint that would reset the redo point.
        var storage = TornStorage.Create(consistencyChecks: true);
        var check = storage.ConsistencyCheck!;
        check.ShadowLimit = 2;
        var (pageId, slot) = storage.Insert("row");
        storage.FillPages(6);
        check.IsCached((long)pageId).ShouldBeFalse();
        storage.Log.Checkpoint([]);
        using var transaction = storage.BeginTransaction();

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => storage.Update(transaction, pageId, slot, "new"));

        // Assert
        failure.Message.ShouldContain($"page {(long)pageId}");
        failure.Message.ShouldContain("invariant P");
        storage.IsPageWriteLocked(pageId).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Consistency check: a mixed workload with steals, rollbacks and checkpoints matches its replay")]
    public void ConsistencyCheck_MixedWorkload_ShouldFindNoDifference()
    {
        // Arrange
        using var storage = TornStorage.Create(poolCapacity: 3, consistencyChecks: true);
        var random = new Random(1253);
        var rows = Enumerable.Range(0, 24).Select(i => storage.Insert($"row {i}".PadRight(1500, '.'))).ToList();

        // Act
        for (int round = 0; round < 40; round++)
        {
            using var transaction = storage.BeginTransaction();
            for (int i = 0; i < 4; i++)
            {
                var (pageId, slot) = rows[random.Next(rows.Count)];
                storage.Update(transaction, pageId, slot, $"round {round}.{i}".PadRight(1500, (char)('a' + random.Next(26))));
            }

            if (round % 5 == 0)
            {
                storage.PageManager.FlushAll();
            }

            if (round % 3 == 0)
            {
                transaction.Rollback();
            }
            else
            {
                transaction.Commit();
            }

            if (round % 7 == 0)
            {
                storage.Checkpoint();
            }
        }

        // Assert
        storage.ConsistencyCheck.ShouldNotBeNull();
        storage.ConsistencyCheck.Checks.ShouldBeGreaterThan(100);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Consistency check: a page changed outside a storage transaction is caught at its next touch")]
    public unsafe void ConsistencyCheck_PageChangedOutsideATransaction_ShouldFailTheNextTouch()
    {
        // Arrange: a page imaged in this checkpoint interval, then changed through a pinned handle
        // with no storage transaction: no delta will ever carry the change.
        var storage = TornStorage.Create(consistencyChecks: true); // abandoned: its close would checkpoint the changed page
        var (pageId, slot) = storage.Insert("row");
        using (var handle = storage.PageManager.GetPage(pageId))
        {
            handle.Page.Pointer[Page.Size - 100] ^= 0xFF;
            handle.MarkDirty();
        }

        var transaction = storage.BeginTransaction();

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => storage.Update(transaction, pageId, slot, "new"));

        // Assert: the touch failed before anything was journaled, and left the page unlocked.
        failure.Message.ShouldContain($"page {(long)pageId}");
        failure.Message.ShouldContain("changed outside a storage transaction");
        failure.Message.ShouldContain($"offset {Page.Size - 100}");
        storage.IsPageWriteLocked(pageId).ShouldBeFalse();
        transaction.Rollback();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Consistency check: a change outside a storage transaction is caught at the checkpoint")]
    public unsafe void ConsistencyCheck_PageChangedOutsideATransaction_ShouldFailTheCheckpoint()
    {
        // Arrange
        using var storage = TornStorage.Create(consistencyChecks: true);
        var (pageId, _) = storage.Insert("row");
        using (var handle = storage.PageManager.GetPage(pageId))
        {
            handle.Page.Pointer[Page.HeaderSize + 1] ^= 0xFF;
            handle.MarkDirty();
        }

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => storage.Checkpoint());

        // Assert
        failure.Message.ShouldContain($"page {(long)pageId}");
        failure.Message.ShouldContain("at the checkpoint");
        using var repaired = storage.PageManager.GetPage(pageId);
        repaired.Page.Pointer[Page.HeaderSize + 1] ^= 0xFF;
        repaired.MarkDirty();
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Consistency check compares replay with both the live and the stored page")]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void ConsistencyCheck_MissingWriteOrUnmarkedChange_ShouldFailBeforePublishing(bool missingWrite)
    {
        // Arrange
        using var storage = TornStorage.Create(consistencyChecks: true);
        var (pageId, _) = storage.Insert("row");
        if (!missingWrite) { storage.PageManager.FlushAll(); }
        using var pin = storage.PageManager.GetPage(pageId);
        if (missingWrite) { pin.Entry.MarkClean(pin.Entry.Version); }
        else { pin.Page.Pointer[Page.Size - 100] ^= 0xFF; }
        var header = storage.HeaderState;

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => storage.Checkpoint());

        // Assert
        failure.Message.ShouldContain($"page {(long)pageId}");
        failure.Message.ShouldContain("at the checkpoint");
        storage.HeaderState.ShouldBe(header);
        if (!missingWrite) { pin.Page.Pointer[Page.Size - 100] ^= 0xFF; }
        pin.MarkDirty();
        storage.Checkpoint();
        storage.ConsistencyCheck!.ShadowCount.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A fresh full image cannot hide a page missed by WRITE")]
    public void ConsistencyCheck_NewImageAfterMissingWrite_ShouldFailBeforePublishing()
    {
        // Arrange. Simulate a missed write followed by a new, still buffered image.
        using var storage = TornStorage.Create(consistencyChecks: true);
        var (pageId, slot) = storage.Insert("old");
        var header = storage.HeaderState;
        var finish = storage.BeginCheckpoint([]);
        using (var pin = storage.PageManager.GetPage(pageId)) { pin.Entry.MarkClean(pin.Entry.Version); }
        using var transaction = storage.BeginTransaction();
        storage.Update(transaction, pageId, slot, "new");

        // Act
        var error = Should.Throw<InvalidOperationException>(() => finish(default));

        // Assert
        error.Message.ShouldContain("at the checkpoint");
        storage.HeaderState.ShouldBe(header);
        transaction.Rollback();
        storage.Checkpoint();
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Consistency check carries an active bracket's new image across END")]
    [InlineData(true)]
    [InlineData(false)]
    public void ConsistencyCheck_FirstTouchBeforeWrite_ShouldPreserveTheNewShadow(bool commit)
    {
        // Arrange. The stored page still holds its initial bytes.
        using var storage = TornStorage.Create(consistencyChecks: true);
        var (pageId, slot) = storage.Insert("old");
        var finish = storage.BeginCheckpoint([]);
        using var transaction = storage.BeginTransaction();

        // Act. The first touch uses the previous chain. Its own chain must survive END.
        storage.Update(transaction, pageId, slot, "new");
        finish(CancellationToken.None);

        // Assert
        storage.ConsistencyCheck!.IsCached((long)pageId).ShouldBeTrue();
        if (commit) { transaction.Commit(); }
        else { transaction.Rollback(); }
        storage.Checkpoint();
        storage.ConsistencyCheck!.ShadowCount.ShouldBe(0);
        using var reopened = TornStorage.Open(storage.CaptureDurable());
        reopened.Read(pageId, slot).ShouldBe(commit ? "new" : "old");
    }

    /// <summary>
    /// A page whose last record is older than the checkpoint has no shadow. A change made to it
    /// outside a storage transaction and marked dirty would reach the data file through the next
    /// write-back, where no journal record describes it (#1253 review, probe A1): the write-back of
    /// a dirty page at or below the redo point is refused.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - Consistency check: a change outside a transaction to a page not imaged since the checkpoint is caught at its write-back")]
    public unsafe void ConsistencyCheck_UnimagedPageChangedOutsideATransaction_ShouldFailItsWriteBack()
    {
        // Arrange
        var storage = TornStorage.Create(consistencyChecks: true); // abandoned: its close would checkpoint the changed page
        var (pageId, _) = storage.Insert("row");
        storage.Checkpoint();
        long durableRedo = storage.RedoLsn;
        using (var handle = storage.PageManager.GetPage(pageId))
        {
            handle.Page.Pointer[Page.Size - 100] ^= 0xFF;
            handle.MarkDirty();
        }

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => storage.Checkpoint());

        // Assert
        failure.Message.ShouldContain($"page {(long)pageId}");
        failure.Message.ShouldContain($"at or below the redo point {durableRedo}");
        failure.Message.ShouldContain("changed outside a storage transaction since the last checkpoint");
    }

    /// <summary>
    /// The touch that images a page with no record since the checkpoint would journal whatever the
    /// pool holds as committed content, a change made outside a storage transaction included
    /// (#1253 review, probe A2): it compares the pool's copy with the data file's first, which also
    /// catches a change never marked dirty.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Storage] - Consistency check: a change outside a transaction to a page not imaged since the checkpoint is caught at the touch that images it")]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void ConsistencyCheck_UnimagedPageChangedOutsideATransaction_ShouldFailTheImagingTouch(bool markDirty)
    {
        // Arrange
        var storage = TornStorage.Create(consistencyChecks: true); // abandoned: its close would checkpoint the changed page
        var (pageId, slot) = storage.Insert("row");
        storage.Checkpoint();
        long checkpointLsn = storage.Log.LastLsn;
        using (var handle = storage.PageManager.GetPage(pageId))
        {
            handle.Page.Pointer[Page.Size - 100] ^= 0xFF;
            if (markDirty)
            {
                handle.MarkDirty();
            }
        }

        var transaction = storage.BeginTransaction();

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => storage.Update(transaction, pageId, slot, "new"));

        // Assert: refused before the image was journaled, and the page left unlocked.
        failure.Message.ShouldContain($"page {(long)pageId}");
        failure.Message.ShouldContain("changed outside a storage transaction since the last checkpoint");
        failure.Message.ShouldContain($"offset {Page.Size - 100}");
        failure.Message.ShouldContain("the data file holds");
        storage.Log.ReadAll().ShouldNotContain(record => record.Type == JournalRecordType.FullPageImage && record.Lsn > checkpointLsn);
        storage.IsPageWriteLocked(pageId).ShouldBeFalse();
        transaction.Rollback();
    }

    /// <summary>
    /// The first page of a new file set and the page manager's raw allocation
    /// and free are exempt from the audit of pages at or below the redo point.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - Consistency check: pages the storage writes outside the journal on purpose are not reported")]
    public void ConsistencyCheck_PagesWrittenOutsideTheJournalOnPurpose_ShouldNotBeReported()
    {
        // Arrange a checkpoint record spanning multiple sectors.
        var storage = TornStorage.Create(consistencyChecks: true);
        long[] writers = [.. Enumerable.Range(1, 1_500).Select(i => (long)i)];
        storage.Insert("row");

        // Act
        storage.Checkpoint(writers);
        storage.FlushHeader();
        storage.Checkpoint(writers);
        storage.Checkpoint(writers.AsSpan(0, 10));
        storage.Checkpoint(writers.AsSpan(0, 10));
        long raw;
        using (var handle = storage.PageManager.AllocatePage(PageType.Data))
        {
            raw = (long)handle.Id;
        }

        storage.Checkpoint();
        storage.PageManager.FreePage((PageId)raw);
        storage.Checkpoint();
        var pages = storage.FillPages(4);
        storage.Checkpoint();
        storage.Dispose();

        // Assert
        storage.ConsistencyCheck!.Checks.ShouldBeGreaterThan(0);
        pages.Length.ShouldBe(4);
    }

    /// <summary>
    /// An open that defers its checkpoint leaves recovered pages above the redo point with no image
    /// the process journaled: the check rebuilds their shadows from the journal itself, so the
    /// recovered pages and the deltas chained onto them are checked too.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - Consistency check: pages recovered without a checkpoint are checked against the journal")]
    public void ConsistencyCheck_RecoveredPagesWithoutACheckpoint_ShouldRebuildShadowsFromTheJournal()
    {
        // Arrange
        var crashed = TornStorage.Create(); // abandoned: a crash
        var rows = Enumerable.Range(0, 6).Select(i => crashed.Insert($"row {i}".PadRight(2500, '.'))).ToList();
        var images = crashed.CaptureDurable();
        var data = new CrashSimulationStream(images.Data, writeThrough: true);
        var journal = new CrashSimulationStream(images.Journal, writeThrough: true);

        // Act
        using var recovered = TornStorage.Open(data, journal, consistencyChecks: true);
        foreach (var (pageId, slot) in rows)
        {
            using var transaction = recovered.BeginTransaction();
            recovered.Update(transaction, pageId, slot, "updated");
            transaction.Commit();
        }

        recovered.Checkpoint();

        // Assert
        recovered.ConsistencyCheck!.Checks.ShouldBeGreaterThanOrEqualTo(2 * rows.Count);
        rows.ShouldAllBe(row => recovered.Read(row.PageId, row.SlotIndex) == "updated");
    }

    /// <summary>
    /// Invariant P: a page above the redo point has a full page image in the journal. A page whose
    /// LSN was raised outside the journal breaks it — its next delta would have nothing to chain
    /// onto — and the check names the invariant when it rebuilds the page's shadow.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - Consistency check: a page above the redo point with no image in the journal breaks invariant P")]
    public void ConsistencyCheck_PageAboveTheRedoPointWithoutAnImage_ShouldNameInvariantP()
    {
        // Arrange: a page last changed before the checkpoint, whose LSN is then raised in the pool
        // while the check is off, so no shadow of it exists.
        using var storage = TornStorage.Create();
        var (pageId, slot) = storage.Insert("row");
        storage.Checkpoint();
        using (var handle = storage.PageManager.GetPage(pageId))
        {
            var page = handle.Page;
            page.Lsn = storage.RedoLsn + 1;
            handle.MarkDirty();
        }

        storage.EnableConsistencyChecks();
        var transaction = storage.BeginTransaction();

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => storage.Update(transaction, pageId, slot, "new"));

        // Assert
        failure.Message.ShouldContain("invariant P");
        transaction.Rollback();
    }
}
