using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// Per-object record chains (#911): data pages carry an owner tag, inserts land on
/// the owner's current write page, owner-scoped iteration touches only the owner's
/// pages, and a chain release returns its pages to the allocator transactionally.
/// </summary>
public sealed partial class StorageOwnerChainTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetOwnerIndexPages")]
    private static extern IReadOnlyList<PageId> IndexDirectory(Storage storage, ulong owner);

    [Fact(DisplayName = "Cohesion Test [Storage] - Index directory snapshots stay sorted and independent through commit and rollback (#1778)")]
    public void GetOwnerIndexPages_AllocationAndRelease_ShouldReturnIndependentSortedSnapshots()
    {
        // Arrange
        using var storage = ChainStorage.Create(new CrashSimulationStream(), new CrashSimulationStream(), poolCapacity: 64);
        var expected = new List<long>();
        foreach (ulong owner in new ulong[] { 17, 19, 17 })
        {
            using var transaction = storage.BeginTransaction();
            using var page = storage.AllocatePageForWrite(transaction, PageType.Index, ownerId: owner);
            if (owner == 17) { expected.Add((long)page.Id); }
            page.MarkDirty(); transaction.Commit();
        }
        var snapshot = IndexDirectory(storage, 17);

        // Act
        using (var rollback = storage.BeginTransaction())
        {
            storage.FreeOwnerPages(rollback, 17).ShouldBe(2);
            IndexDirectory(storage, 17).Select(page => (long)page).ShouldBe(expected);
        }
        IndexDirectory(storage, 17).Select(page => (long)page).ShouldBe(expected);
        using (var release = storage.BeginTransaction())
        {
            storage.FreeOwnerPages(release, 17).ShouldBe(2);
            release.Commit();
        }

        // Assert
        snapshot.Select(page => (long)page).ShouldBe(expected.Order());
        IndexDirectory(storage, 17).ShouldBeEmpty();
        IndexDirectory(storage, 999).ShouldBeEmpty();
        IndexDirectory(storage, 19).Count.ShouldBe(1);
        storage.GetOwnerPages(17).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Only committed index allocations remain in the owner directory after reopen")]
    public void FreeOwnerPages_IndexOwners_ShouldRecoverAndReclaimWithoutJoiningRowScans()
    {
        // Arrange
        var data = new CrashSimulationStream();
        var journal = new CrashSimulationStream();
        using var storage = ChainStorage.Create(data, journal, poolCapacity: 64);
        using (var transaction = storage.BeginTransaction())
        {
            using var page = storage.AllocatePageForWrite(transaction, PageType.Index, ownerId: 17);
            page.MarkDirty();
            transaction.Commit();
        }
        PageId discarded;
        using (var rollback = storage.BeginTransaction())
        {
            using var page = storage.AllocatePageForWrite(rollback, PageType.Index, ownerId: 17);
            discarded = page.Id;
            page.MarkDirty();
        }
        storage.GetOwnerIndexPageCount(17).ShouldBe(1);
        storage.FreeSpaceMap.IsAllocated(discarded).ShouldBeFalse();
        storage.GetOwnerPages(17).ShouldBeEmpty();
        storage.GetOwnerPageCount(17).ShouldBe(0);
        storage.Checkpoint();

        // Act
        using var recovered = ChainStorage.Open(data.CaptureDurable(), journal.CaptureDurable());
        long free = recovered.FreeSpaceMap.FreePageCount;
        recovered.GetOwnerIndexPageCount(17).ShouldBe(1);
        recovered.FreeSpaceMap.IsAllocated(discarded).ShouldBeFalse();
        using (var batch = recovered.BeginTransaction())
        {
            recovered.FreeOwnerPages(batch, 17, 1).ShouldBe(1);
            batch.Commit();
        }
        using (var batch = recovered.BeginTransaction())
        {
            recovered.FreeOwnerPages(batch, 17, 1).ShouldBe(0);
            batch.Commit();
        }

        // Assert
        recovered.FreeSpaceMap.FreePageCount.ShouldBe(free + 1);
        using var repeated = recovered.BeginTransaction();
        recovered.FreeOwnerPages(repeated, 17, 1).ShouldBe(0);
        repeated.Commit();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Bounded owner reclamation commits exact FSM deltas and rolls back safely")]
    public void FreeOwnerPages_BoundedBatches_ShouldFreeEachPageExactlyOnce()
    {
        // Arrange
        using var storage = ChainStorage.Create(new CrashSimulationStream(), new CrashSimulationStream(), poolCapacity: 64);
        FillOwner(storage, ownerId: 7, "record", count: 250, recordSize: 400);
        int pages = storage.GetOwnerPages(7).Count;
        long free = storage.FreeSpaceMap.FreePageCount;

        // Act: an interrupted batch restores its pages; completed batches are bounded.
        using (var rollback = storage.BeginTransaction())
        {
            storage.FreeOwnerPages(rollback, 7, 3).ShouldBe(3);
        }
        storage.GetOwnerPages(7).Count.ShouldBe(pages);
        int total = 0;
        while (storage.GetOwnerPageCount(7) != 0)
        {
            using var batch = storage.BeginTransaction();
            int count = storage.FreeOwnerPages(batch, 7, 3);
            count.ShouldBeInRange(1, 3);
            batch.Commit();
            total += count;
            storage.FreeSpaceMap.FreePageCount.ShouldBe(free + total);
        }

        // Assert
        total.ShouldBe(pages);
        using var repeat = storage.BeginTransaction();
        storage.FreeOwnerPages(repeat, 7, 3).ShouldBe(0);
        repeat.Commit();
        storage.FreeSpaceMap.FreePageCount.ShouldBe(free + pages);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Owner page counts follow the record directory through release and restart")]
    public void GetOwnerPageCount_RecordChainChanges_ShouldMatchTheDirectory()
    {
        // Arrange
        var data = new CrashSimulationStream(writeThrough: true);
        var journal = new CrashSimulationStream();
        int remaining;
        using (var storage = ChainStorage.Create(data, journal))
        {
            Check(storage, 0);
            using (var insert = storage.BeginTransaction())
            {
                using var index = storage.AllocatePageForWrite(insert, PageType.Index, ownerId: 7);
                index.MarkDirty();
                var first = storage.Insert(insert, 7, new byte[5000]);
                Check(storage, 1);
                storage.Insert(insert, 7, new byte[5000]);
                Check(storage, 2);
                storage.Delete(insert, first.PageId, first.SlotIndex);
                Check(storage, 2);
                insert.Commit();
            }
            Check(storage, 1);
            FillOwner(storage, 7, "record", 60);
            remaining = storage.GetOwnerPages(7).Count;
            remaining.ShouldBeGreaterThan(2);

            // Act
            using (var rollback = storage.BeginTransaction())
            {
                storage.FreeOwnerPages(rollback, 7, 2).ShouldBe(2);
                Check(storage, remaining);
                rollback.Rollback();
            }
            Check(storage, remaining);
            using (var release = storage.BeginTransaction())
            {
                storage.FreeOwnerPages(release, 7, 2).ShouldBe(2);
                Check(storage, remaining);
                release.Commit();
            }
            Check(storage, remaining - 2);
        }

        // Assert
        using var reopened = ChainStorage.Open(data.CaptureDurable(), journal.CaptureDurable());
        Check(reopened, remaining - 2);
        reopened.GetOwnerIndexPageCount(7).ShouldBe(1);

        static void Check(Storage storage, int expected)
        {
            storage.GetOwnerPages(7).Count.ShouldBe(expected);
            storage.GetOwnerPageCount(7).ShouldBe(storage.GetOwnerPages(7).Count);
            storage.GetOwnerPageCount(99).ShouldBe(storage.GetOwnerPages(99).Count);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Owner page counts do not allocate page-directory snapshots")]
    public void GetOwnerPageCount_RepeatedProbe_ShouldAvoidDirectoryAllocations()
    {
        // Arrange
        using var storage = ChainStorage.Create(new CrashSimulationStream(), new CrashSimulationStream(), poolCapacity: 64);
        FillOwner(storage, ownerId: 7, "record", count: 250, recordSize: 400);
        int pages = storage.GetOwnerPages(7).Count;
        pages.ShouldBeGreaterThan(10);
        storage.GetOwnerPageCount(7).ShouldBe(pages);
        storage.GetOwnerPageCount(99).ShouldBe(0);
        int total = 0;

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int attempt = 0; attempt < 1000; attempt++)
        {
            total += storage.GetOwnerPageCount(7) + storage.GetOwnerPageCount(99);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        total.ShouldBe(1000 * pages);
        allocated.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Index owner presence is allocation-free and follows committed releases (#1808)")]
    public void GetOwnerIndexPageCount_RepeatedProbe_ShouldTrackCommittedAllocationWithoutSnapshots()
    {
        // Arrange.
        using var storage = ChainStorage.Create(new CrashSimulationStream(), new CrashSimulationStream(), poolCapacity: 64);
        using (var transaction = storage.BeginTransaction())
        {
            for (int page = 0; page < 130; page++)
            { using var handle = storage.AllocatePageForWrite(transaction, PageType.Index, ownerId: 7); handle.MarkDirty(); }
            transaction.Commit();
        }
        storage.GetOwnerPageCount(7).ShouldBe(0);
        storage.GetOwnerIndexPageCount(7).ShouldBe(130);
        int hits = 0;

        // Act.
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int attempt = 0; attempt < 1000; attempt++)
        { if ((storage.GetOwnerIndexPageCount(7) != 0)) { hits++; } }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        using (var rollback = storage.BeginTransaction()) { storage.FreeOwnerPages(rollback, 7); }
        (storage.GetOwnerIndexPageCount(7) != 0).ShouldBeTrue();
        int freed = 0;
        while ((storage.GetOwnerIndexPageCount(7) != 0))
        {
            using var transaction = storage.BeginTransaction();
            freed += storage.FreeOwnerPages(transaction, 7, 64);
            transaction.Commit();
        }

        // Assert.
        hits.ShouldBe(1000);
        allocated.ShouldBe(0);
        freed.ShouldBe(130);
        (storage.GetOwnerIndexPageCount(7) != 0).ShouldBeFalse();
    }

    /// <summary>
    /// A concrete storage exposing owner-scoped record operations for the tests.
    /// </summary>
    private sealed class ChainStorage : Storage
    {
        private ChainStorage(StorageStream data, StorageStream journal, int poolCapacity)
            : base(StorageModel.Custom, data, journal, new StorageStream(new System.IO.MemoryStream()), poolCapacity)
        {
        }

        public static ChainStorage Create(CrashSimulationStream data, CrashSimulationStream journal, int poolCapacity = 16)
        {
            var storage = new ChainStorage(new StorageStream(data), new StorageStream(journal), poolCapacity);
            storage.InitializeNew((Name)"owner-chains");
            return storage;
        }

        public static ChainStorage Open(byte[] data, byte[] journal, int poolCapacity = 16)
        {
            var storage = new ChainStorage(
                new StorageStream(new CrashSimulationStream(data, writeThrough: true)),
                new StorageStream(new CrashSimulationStream(journal)),
                poolCapacity);
            storage.OpenExisting();
            return storage;
        }

        public (PageId PageId, int SlotIndex) Insert(StorageTransaction transaction, ulong ownerId, byte[] data)
            => InsertRecord(transaction, ownerId, data);

        public void Delete(StorageTransaction transaction, PageId pageId, int slotIndex)
            => DeleteRecord(transaction, pageId, slotIndex);

        public string[] ScanText(ulong ownerId)
        {
            var results = new System.Collections.Generic.List<string>();
            using var iterator = GetUnitIterator(ownerId);
            while (iterator.MoveNext())
            {
                results.Add(Encoding.UTF8.GetString(iterator.Current.Data.Span));
            }
            return results.ToArray();
        }
    }

    private static byte[] Text(string value) => Encoding.UTF8.GetBytes(value);

    [Fact(DisplayName = "Cohesion Test [Storage] - Owner page presence follows commit, rollback and page reuse")]
    public void DeleteFinalSlot_CommitOrRollback_ShouldMaintainOwnerPagePresence()
    {
        // Arrange
        using var storage = ChainStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());
        storage.GetOwnerPageCount(7).ShouldBe(0);
        (PageId PageId, int SlotIndex) location;
        using (var transaction = storage.BeginTransaction())
        {
            location = storage.Insert(transaction, 7, Text("retained"));
            transaction.Commit();
        }

        // Act: an uncommitted deletion still owns its page, and rollback restores its record.
        using (var rollback = storage.BeginTransaction())
        {
            storage.Delete(rollback, location.PageId, location.SlotIndex);
            storage.FreeSpaceMap.IsAllocated(location.PageId).ShouldBeTrue();
            storage.GetOwnerPageCount(7).ShouldBeGreaterThan(0);
            rollback.Rollback();
        }
        // Assert
        storage.ScanText(7).ShouldBe(new[] { "retained" });
        storage.GetOwnerPages(7).ShouldContain(location.PageId);
        storage.GetOwnerPageCount(7).ShouldBeGreaterThan(0);

        using (var deleting = storage.BeginTransaction())
        {
            storage.Delete(deleting, location.PageId, location.SlotIndex);
            storage.FreeSpaceMap.IsAllocated(location.PageId).ShouldBeTrue();
            deleting.Commit();
        }
        storage.FreeSpaceMap.IsAllocated(location.PageId).ShouldBeFalse();
        storage.GetOwnerPages(7).ShouldBeEmpty();
        storage.GetOwnerPageCount(7).ShouldBe(0);

        using (var inserting = storage.BeginTransaction())
        {
            var reused = storage.Insert(inserting, 9, Text("replacement"));
            reused.PageId.ShouldBe(location.PageId);
            inserting.Commit();
        }
        storage.ScanText(7).ShouldBeEmpty();
        storage.ScanText(9).ShouldBe(new[] { "replacement" });
        storage.GetOwnerPageCount(7).ShouldBe(0);
        storage.GetOwnerPageCount(9).ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// Fills the owner's chain with enough records to span several pages.
    /// </summary>
    private static void FillOwner(ChainStorage storage, ulong ownerId, string prefix, int count, int recordSize = 512)
    {
        using var transaction = storage.BeginTransaction();

        for (int i = 0; i < count; i++)
        {
            byte[] record = new byte[recordSize];
            Encoding.UTF8.GetBytes($"{prefix}-{i}").CopyTo(record, 0);
            storage.Insert(transaction, ownerId, record);
        }

        transaction.Commit();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Owner chains: inserts segregate into disjoint per-owner pages")]
    public void InsertRecord_PerOwner_ShouldSegregatePages()
    {
        // Arrange
        var storage = ChainStorage.Create(new CrashSimulationStream(), new CrashSimulationStream());

        // Act: interleave two owners' inserts in one transaction.
        using (var transaction = storage.BeginTransaction())
        {
            for (int i = 0; i < 40; i++)
            {
                storage.Insert(transaction, 7, new byte[300]);
                storage.Insert(transaction, 9, new byte[300]);
            }

            transaction.Commit();
        }

        // Assert: the owners' page sets are non-empty and disjoint.
        var pagesOf7 = storage.GetOwnerPages(7).Select(page => (long)page).ToHashSet();
        var pagesOf9 = storage.GetOwnerPages(9).Select(page => (long)page).ToHashSet();

        pagesOf7.ShouldNotBeEmpty();
        pagesOf9.ShouldNotBeEmpty();
        pagesOf7.Overlaps(pagesOf9).ShouldBeFalse();

        storage.ScanText(7).Length.ShouldBe(40);
        storage.ScanText(9).Length.ShouldBe(40);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Owner chains: an owner-scoped scan visits only the owner's pages")]
    public void GetUnitIterator_OwnerScoped_ShouldVisitOnlyOwnerPages()
    {
        // Arrange: a large owner spanning many pages and a one-record owner.
        var storage = ChainStorage.Create(new CrashSimulationStream(), new CrashSimulationStream(), poolCapacity: 64);
        FillOwner(storage, ownerId: 2, "big", count: 200, recordSize: 700);

        using (var transaction = storage.BeginTransaction())
        {
            storage.Insert(transaction, 3, Text("small-row"));
            transaction.Commit();
        }

        storage.GetOwnerPages(2).Count.ShouldBeGreaterThan(10);

        // Act: scan the small owner and count the pages the iterator pins.
        long pagesVisited;
        using (var iterator = storage.GetUnitIterator(3))
        {
            while (iterator.MoveNext())
            {
            }

            pagesVisited = iterator.PagesVisited;
        }

        // Assert: the scan cost is the small owner's chain, independent of the
        // large owner's size — O(object), not O(storage).
        pagesVisited.ShouldBe(storage.GetOwnerPages(3).Count);
        pagesVisited.ShouldBeLessThanOrEqualTo(2);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Owner chains: a committed release returns the chain's pages to the allocator")]
    public void FreeOwnerPages_OnCommit_ShouldReturnPagesToAllocator()
    {
        // Arrange
        var storage = ChainStorage.Create(new CrashSimulationStream(), new CrashSimulationStream(), poolCapacity: 64);
        FillOwner(storage, ownerId: 5, "victim", count: 100, recordSize: 700);

        long totalPagesBefore = storage.PageManager.PageCount;
        int chainSize = storage.GetOwnerPages(5).Count;
        chainSize.ShouldBeGreaterThan(5);

        // Act: release the chain in a committed transaction.
        int released;
        using (var transaction = storage.BeginTransaction())
        {
            released = storage.FreeOwnerPages(transaction, 5);
            transaction.Commit();
        }

        // Assert: the chain is gone, the pages are free, and a new owner's inserts
        // reuse them without growing the file.
        released.ShouldBe(chainSize);
        storage.GetOwnerPages(5).ShouldBeEmpty();
        storage.ScanText(5).ShouldBeEmpty();
        storage.FreeSpaceMap.FreePageCount.ShouldBeGreaterThanOrEqualTo(chainSize);

        FillOwner(storage, ownerId: 6, "recycled", count: 100, recordSize: 700);
        storage.PageManager.PageCount.ShouldBe(totalPagesBefore);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Owner chains: a rolled-back release restores the chain untouched")]
    public void FreeOwnerPages_OnRollback_ShouldRestoreChain()
    {
        // Arrange
        var storage = ChainStorage.Create(new CrashSimulationStream(), new CrashSimulationStream(), poolCapacity: 64);
        FillOwner(storage, ownerId: 5, "kept", count: 30, recordSize: 400);

        int chainSize = storage.GetOwnerPages(5).Count;
        long freeBefore = storage.FreeSpaceMap.FreePageCount;

        // Act
        using (var transaction = storage.BeginTransaction())
        {
            storage.FreeOwnerPages(transaction, 5);
            transaction.Rollback();
        }

        // Assert: the pages never reached the allocator and the records read back.
        storage.GetOwnerPages(5).Count.ShouldBe(chainSize);
        storage.FreeSpaceMap.FreePageCount.ShouldBe(freeBefore);
        storage.ScanText(5).Length.ShouldBe(30);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Owner chains: reopening rebuilds the directory from page headers")]
    public void OpenExisting_AfterCleanShutdown_ShouldRebuildOwnerDirectory()
    {
        // Arrange: two owners, clean shutdown (dispose checkpoints).
        var data = new CrashSimulationStream(writeThrough: true);
        var journal = new CrashSimulationStream();
        var storage = ChainStorage.Create(data, journal, poolCapacity: 64);

        FillOwner(storage, ownerId: 11, "a", count: 25, recordSize: 400);
        FillOwner(storage, ownerId: 12, "b", count: 25, recordSize: 400);
        int pagesOf11 = storage.GetOwnerPages(11).Count;
        storage.Dispose();

        // Act
        using var reopened = ChainStorage.Open(data.CaptureDurable(), journal.CaptureDurable());

        // Assert: the directory is rebuilt from headers and scoped scans work; new
        // inserts continue the rebuilt chain rather than starting a new one.
        reopened.GetOwnerPages(11).Count.ShouldBe(pagesOf11);
        reopened.GetOwnerPageCount(11).ShouldBeGreaterThan(0);
        reopened.GetOwnerPageCount(99).ShouldBe(0);
        reopened.ScanText(11).Length.ShouldBe(25);
        reopened.ScanText(12).Length.ShouldBe(25);

        using (var transaction = reopened.BeginTransaction())
        {
            reopened.Insert(transaction, 11, Text("post-reopen"));
            transaction.Commit();
        }

        reopened.ScanText(11).Length.ShouldBe(26);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Owner chains: a committed release survives a crash with no page flush")]
    public void Recovery_CommittedFreeWithoutPageFlush_ShouldBeRedone()
    {
        // Arrange: build a chain, make its pages durable, then release it and crash
        // with only the journal durable.
        var data = new CrashSimulationStream();
        var journal = new CrashSimulationStream();
        var storage = ChainStorage.Create(data, journal, poolCapacity: 64);

        FillOwner(storage, ownerId: 4, "doomed", count: 30, recordSize: 400);
        storage.PageManager.FlushAll();
        data.Flush();

        using (var transaction = storage.BeginTransaction())
        {
            storage.FreeOwnerPages(transaction, 4);
            transaction.Commit();
        }

        // Act: crash — the freed page images live only in the journal.
        using var recovered = ChainStorage.Open(data.CaptureDurable(), journal.CaptureDurable());

        // Assert: recovery replays the release; the chain is gone and its pages are free.
        recovered.GetOwnerPages(4).ShouldBeEmpty();
        recovered.GetOwnerPageCount(4).ShouldBe(0);
        recovered.ScanText(4).ShouldBeEmpty();
        recovered.FreeSpaceMap.FreePageCount.ShouldBeGreaterThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Owner chains: an uncommitted release is undone by recovery")]
    public void Recovery_UncommittedFreeWithStolenWrites_ShouldRestoreChain()
    {
        // Arrange: worst-case steal — the retyped Free pages reach the data file
        // before the release ever commits.
        var data = new CrashSimulationStream(writeThrough: true);
        var journal = new CrashSimulationStream();
        var storage = ChainStorage.Create(data, journal, poolCapacity: 64);

        FillOwner(storage, ownerId: 8, "survivor", count: 30, recordSize: 400);

        var transaction = storage.BeginTransaction();
        storage.FreeOwnerPages(transaction, 8);
        storage.PageManager.FlushAll(); // steal: freed images hit the data stream

        // Act: crash without committing.
        using var recovered = ChainStorage.Open(data.CaptureDurable(), journal.CaptureDurable());

        // Assert: the before-images restore the chain — records and directory intact.
        recovered.ScanText(8).Length.ShouldBe(30);
        recovered.GetOwnerPages(8).ShouldNotBeEmpty();
        recovered.GetOwnerPageCount(8).ShouldBeGreaterThan(0);
    }
}
