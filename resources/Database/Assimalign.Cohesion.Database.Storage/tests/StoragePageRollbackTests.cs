using System;
using System.Buffers.Binary;
using System.Linq;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

public sealed class StoragePageRollbackTests
{
    private readonly ITestOutputHelper _output;

    public StoragePageRollbackTests(ITestOutputHelper output) => _output = output;

    [Theory(DisplayName = "Cohesion Test [Storage] - Rollback: record, index and overflow reservations return to the allocator exactly once")]
    [InlineData(false)]
    [InlineData(true)]
    public void Rollback_MixedAllocations_ShouldRestoreCountsAndReuseEveryId(bool spill)
    {
        // Arrange with recycled ids so the high-water mark stays fixed.
        using var storage = TornStorage.Create(consistencyChecks: true);
        var seed = storage.FillPages(3);
        Counts(storage).ShouldBe((5L, 0L, 3, 0));
        storage.FreeAll(seed);
        if (spill) { storage.PreImageBudget = 1; }
        var before = Counts(storage);
        before.ShouldBe((2L, 3L, 0, 0));
        using var bracket = storage.BeginTransaction();
        var ids = AllocateThree(storage, bracket);
        Counts(storage).ShouldBe((5L, 0L, 1, 1));
        bracket.SpilledPreImages.ShouldBe(spill ? 3 : 0);

        // Act
        bracket.Rollback();

        // Assert
        Counts(storage).ShouldBe(before);
        foreach (var id in ids)
        {
            storage.FreeSpaceMap.IsAllocated(id).ShouldBeFalse();
            storage.IsPageWriteLocked(id).ShouldBeFalse();
        }
        using var next = storage.BeginTransaction();
        AllocateThree(storage, next).ShouldBe(ids);
        next.Commit();
        Counts(storage).ShouldBe((5L, 0L, 1, 1));
        storage.Checkpoint();
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Page release: allocating and freeing in the same bracket returns the id once")]
    [InlineData(false)]
    [InlineData(true)]
    public void FreeOwnerPages_NewAndExistingPages_ShouldApplyOnlyTheMatchingReleases(bool commit)
    {
        // Arrange
        using var storage = TornStorage.Create();
        var existing = (PageId)storage.FillPages(1)[0];
        using var bracket = storage.BeginTransaction();
        var allocated = storage.Insert(bracket, 7, new byte[5000]).PageId;
        storage.FreeOwnerPages(bracket, 7).ShouldBe(2);
        storage.FreeSpaceMap.FreePageCount.ShouldBe(0L);

        // Act
        if (commit) { bracket.Commit(); }
        else { bracket.Rollback(); }

        // Assert
        storage.FreeSpaceMap.FreePageCount.ShouldBe(commit ? 2L : 1L);
        storage.FreeSpaceMap.IsAllocated(existing).ShouldBe(!commit);
        storage.FreeSpaceMap.IsAllocated(allocated).ShouldBeFalse();
        storage.GetOwnerPages(7).Count.ShouldBe(commit ? 0 : 1);
        storage.CountRecords(7).ShouldBe(commit ? 0 : 1);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Rollback: a latched child is reclaimed after its parent is restored and every write lock is released")]
    public void Rollback_LatchedChildAllocatedFirst_ShouldUnlinkAndUnlockBeforeReuse()
    {
        // Arrange
        using var storage = TornStorage.Create();
        var latch = new StoragePageLatch();
        var parent = CreateParent(storage);
        using var bracket = storage.BeginTransaction();
        var child = LinkNewChild(storage, bracket, latch, parent);

        using var parentPin = storage.PageManager.GetPage(parent);
        using var childPin = storage.PageManager.GetPage(child);
        int releases = 0;
        bool locked = false;
        storage.FreeSpaceMap.Freed = id =>
        {
            releases++;
            id.ShouldBe(child);
            latch.IsWriteHeld.ShouldBeTrue();
            locked = storage.IsPageWriteLocked(child) || storage.IsPageWriteLocked(parent) || bracket.IsActive;
            BinaryPrimitives.ReadInt64LittleEndian(parentPin.Page.AsBodySpan()).ShouldBe(0L);
            childPin.Page.Type.ShouldBe(PageType.Reclaimed);
            childPin.Page.OwnerId.ShouldBe(0UL);
            storage.GetOwnerIndexPages(7).ShouldBe(new[] { parent });
        };

        // Act
        try { bracket.Rollback(); }
        finally { storage.FreeSpaceMap.Freed = null; }

        // Assert
        releases.ShouldBe(1);
        locked.ShouldBeFalse();
        latch.IsWriteHeld.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Rollback: a parent that cannot be restored keeps its new child, and the storage goes offline before the latch is released")]
    public void Rollback_ParentPinRefused_ShouldKeepTheChildAndGoOffline()
    {
        // Arrange the child first, then evict the parent from the only frame.
        using var storage = TornStorage.Create(poolCapacity: 1);
        var latch = new StoragePageLatch();
        var parent = CreateParent(storage);
        using var bracket = storage.BeginTransaction();
        var child = LinkNewChild(storage, bracket, latch, parent);
        bool latched = false;
        storage.OnOffline = _ => latched = latch.IsWriteHeld;

        // Act
        using (var held = storage.PageManager.GetPage(child))
        {
            var error = Should.Throw<StorageOfflineException>(bracket.Rollback);

            // Assert: a reader that enters the latch now finds the storage offline.
            error.Cause.ShouldBe(StorageOfflineCause.PageRestore);
            error.InnerException.ShouldBeOfType<StorageIOException>();
            latched.ShouldBeTrue();
            latch.IsWriteHeld.ShouldBeFalse();
            bracket.IsActive.ShouldBeFalse();
            storage.HasActiveTransactions.ShouldBeFalse();
            held.Page.Type.ShouldBe(PageType.Index);
            storage.IsPageWriteLocked(child).ShouldBeFalse();
            storage.FreeSpaceMap.IsAllocated(child).ShouldBeTrue();
            storage.GetOwnerIndexPageCount(7).ShouldBe(2);
        }
        using var reopened = TornStorage.Open(storage.CaptureLive());
        reopened.GetOwnerIndexPages(7).ShouldBe(new[] { parent });
        reopened.FreeSpaceMap.IsAllocated(child).ShouldBeFalse();
        using var restored = reopened.PageManager.GetPage(parent);
        BinaryPrimitives.ReadInt64LittleEndian(restored.Page.AsBodySpan()).ShouldBe(0L);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Rollback: a scan with an old owner snapshot skips reclaimed and reassigned pages")]
    public void MoveNext_SnapshotBeforeRollback_ShouldSkipReclaimedPagesAndKeepCommittedRows()
    {
        // Arrange
        using var storage = TornStorage.Create();
        var kept = (PageId)storage.FillPages(1)[0];
        using var bracket = storage.BeginTransaction();
        var added = storage.Insert(bracket, 7, new byte[5000]).PageId;
        storage.Insert(bracket, 7, [42]).PageId.ShouldBe(added);
        using var snapshot = storage.GetUnitIterator(7);
        using var pinned = storage.GetUnitIterator(7);
        pinned.MoveNext().ShouldBeTrue();
        pinned.Current.PageId.ShouldBe(kept);
        pinned.MoveNext().ShouldBeTrue();
        pinned.Current.PageId.ShouldBe(added);

        // Act
        bracket.Rollback();

        // Assert
        pinned.MoveNext().ShouldBeFalse();
        snapshot.MoveNext().ShouldBeTrue();
        snapshot.Current.PageId.ShouldBe(kept);
        snapshot.MoveNext().ShouldBeFalse();
        using var reuse = storage.BeginTransaction();
        storage.Insert(reuse, 9, [99]).PageId.ShouldBe(added);
        reuse.Commit();
        snapshot.Reset();
        snapshot.MoveNext().ShouldBeTrue();
        snapshot.Current.PageId.ShouldBe(kept);
        snapshot.MoveNext().ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Redo: immediate reuse at rollback survives a crash with only the old owner's bytes on disk")]
    public void Recovery_ReuseAtFree_ShouldKeepTheNextCommit()
    {
        // Arrange
        using var storage = TornStorage.Create(consistencyChecks: true);
        var first = storage.BeginTransaction(); // Abandoned on simulated power loss.
        var id = storage.Insert(first, 7, [11]).PageId;
        storage.PageManager.FlushAll();

        // Act at the first instant the id can be taken, before Rollback returns.
        int reused = 0;
        storage.FreeSpaceMap.Freed = freed =>
        {
            freed.ShouldBe(id);
            using var second = storage.BeginTransaction();
            storage.Insert(second, 9, [22]).PageId.ShouldBe(id);
            second.Commit();
            reused++;
        };
        try { first.Rollback(); }
        finally { storage.FreeSpaceMap.Freed = null; }
        storage.Log.Flush(forceDurable: true);
        var images = storage.CaptureDurable();

        // Assert
        reused.ShouldBe(1);
        storage.ReadBytes(id, 0).ShouldBe(new byte[] { 22 });
        using var reopened = TornStorage.Open(images);
        reopened.GetOwnerPages(7).ShouldBeEmpty();
        reopened.GetOwnerPages(9).ShouldBe(new[] { id });
        reopened.ReadBytes(id, 0).ShouldBe(new byte[] { 22 });
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Redo: every write of an allocating bracket and its rollback recovers unowned reusable ids")]
    public void Recovery_PowerLossAtEveryAllocationAndRollbackWrite_ShouldReturnAllPages()
    {
        // Arrange a dry run to enumerate extension, journal, steal and restore writes.
        int writes = Run(0, 0);
        for (int write = 1; write <= writes; write++)
        {
            // Act and assert at every sector boundary of a page, including both ends.
            for (int sectors = 0; sectors <= Page.Size / 512; sectors++) { Run(write, sectors); }
        }
        _output.WriteLine($"{writes} writes, {writes * (Page.Size / 512 + 1)} power losses");

        static int Run(int cut, int sectors)
        {
            var point = new CrashPoint { DurableSectors = sectors };
            var storage = TornStorage.Create(point, poolCapacity: 1);
            int start = point.Writes;
            if (cut != 0) { point.CrashAtWrite = start + cut; }

            void AllocateAndRollBack()
            {
                var bracket = storage.BeginTransaction();
                var ids = AllocateThree(storage, bracket);
                // A one-frame pool has already evicted the first two dirty pages.
                storage.PageManager.FlushAll();
                var stolen = storage.CaptureDurable();
                var types = new[] { PageType.Data, PageType.Index, PageType.Overflow };
                for (int i = 0; i < ids.Length; i++)
                {
                    int offset = (int)ids[i].Value * Page.Size;
                    stolen.Data[offset + Page.TypeFieldOffset].ShouldBe((byte)types[i]);
                }
                VerifyRecovery(stolen);
                int restoring = point.Writes;
                bracket.Rollback();
                point.Writes.ShouldBeGreaterThan(restoring);
                storage.Log.Flush(forceDurable: true);
                JournalImage.Frames(storage.CaptureDurable().Journal).Last().Type.ShouldBe(JournalRecordType.RollbackTransaction);
            }

            if (cut == 0) { AllocateAndRollBack(); }
            else { SimulatedPowerLossException.ShouldBeThrownBy(AllocateAndRollBack, $"write {cut}, sectors {sectors}"); }
            VerifyRecovery(storage.CaptureDurable());
            return point.Writes - start;
        }

        static void VerifyRecovery((byte[] Data, byte[] Journal) images)
        {
            using var recovered = TornStorage.Open(images);
            // A lost extension leaves the id beyond EOF. Either way it is next in line.
            long extended = recovered.PageManager.PageCount - 2;
            Counts(recovered).ShouldBe((2L, extended, 0, 0));
            recovered.GetIndexOwners(0).ShouldBeEmpty();
            recovered.GetOwnerPages(0).ShouldBe(new PageId[] { 1 });
            for (long id = 2; id < 5; id++) { recovered.FreeSpaceMap.IsAllocated(id).ShouldBeFalse(); }
            using var retry = recovered.BeginTransaction();
            AllocateThree(recovered, retry).ShouldBe(new PageId[] { 2, 3, 4 });
            retry.Commit();
        }
    }

    private static PageId CreateParent(TornStorage storage)
    {
        using var seed = storage.BeginTransaction();
        PageId parent;
        using (var root = storage.AllocatePageForWrite(seed, PageType.Index, 7)) { parent = root.Id; }
        seed.Commit();
        return parent;
    }

    private static PageId LinkNewChild(TornStorage storage, StorageTransaction bracket, StoragePageLatch latch, PageId parent)
    {
        latch.EnterWrite();
        try
        {
            PageId child;
            using (var leaf = storage.AllocatePageForWrite(bracket, PageType.Index, latch, 7)) { child = leaf.Id; }
            using var root = storage.OpenPageForWrite(bracket, parent, latch);
            BinaryPrimitives.WriteInt64LittleEndian(root.Page.AsBodySpan(), (long)child);
            root.MarkDirty();
            return child;
        }
        finally { latch.ExitWrite(); }
    }

    private static (long Allocated, long Free, int Data, int Index) Counts(Storage storage)
        => (storage.PageManager.PageCount - storage.PageManager.FreePageCount, storage.PageManager.FreePageCount,
            storage.GetOwnerPages(7).Count, storage.GetOwnerIndexPageCount(7));

    private static PageId[] AllocateThree(TornStorage storage, StorageTransaction bracket)
    {
        var data = storage.Insert(bracket, 7, [1]).PageId;
        PageId index;
        using (var node = storage.AllocatePageForWrite(bracket, PageType.Index, 7))
        {
            index = node.Id;
            node.Page.AsBodySpan()[0] = 2;
            node.MarkDirty();
        }
        using var continuation = storage.AllocatePageForWrite(bracket, PageType.Overflow, 7);
        var page = continuation.Page;
        page.Flags = PageFlags.Overflow;
        page.OverflowSize = 1;
        page.AsBodySpan()[0] = 3;
        continuation.MarkDirty();
        return [data, index, continuation.Id];
    }
}
