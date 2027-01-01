using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// The memory bound on a bracket's page copies, compact images and spilled locations.
/// </summary>
public sealed class StoragePreImageTests
{
    private const int poolValue = 128;
    private const int tenPools = 10 * poolValue;

    /// <summary>
    /// An index build in one bracket allocates and fills page after page: ten times the pool here.
    /// Each pre-image is a cleared, reclaimed page, so the bracket holds a few dozen bytes per page
    /// where it used to hold 8 KiB, and spills nothing.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - Pre-images: a bracket that allocates ten times the pool keeps compact pre-images and spills none")]
    public void Commit_IndexBuildTouchingTenTimesThePool_ShouldKeepCompactPreImages()
    {
        // Arrange a 128-page (1 MiB) pool with the minimum budget.
        var storage = MemoryStorage.Create(poolValue); // abandoned: a process crash
        var pages = new List<PageId>();

        // Act: one bracket builds 1,280 index-like pages, about half full.
        using (var transaction = storage.BeginTransaction())
        {
            for (int i = 0; i < tenPools; i++)
            {
                using var handle = storage.AllocatePageForWrite(transaction, PageType.Index);
                Fill(handle.Page.AsBodySpan()[..4000], seed: i);
                handle.MarkDirty();
                pages.Add(handle.Id);
            }

            transaction.Commit();
        }

        long peak = storage.PeakPreImageBytes;
        long spilled = storage.SpilledPreImages;
        using var recovered = MemoryStorage.Open(storage.Capture(), poolValue);

        // Assert: under 2% of the 10 MiB that full copies of the pre-images cost.
        storage.PreImageBudget.ShouldBe(Storage.MinimumPreImageBudget);
        spilled.ShouldBe(0L);
        peak.ShouldBeLessThan(tenPools * (long)Page.Size / 50, $"peak {peak} bytes");
        storage.PreImageBytes.ShouldBe(0L);
        foreach (int i in new[] { 0, 1, tenPools / 2, tenPools - 1 })
        {
            var expected = new byte[4000];
            Fill(expected, seed: i);
            recovered.PageBytes(pages[i]).AsSpan(Page.HeaderSize, 4000).ToArray().ShouldBe(expected);
        }
    }

    /// <summary>
    /// A bracket that changes ten times the pool of existing, full pages: past the budget each
    /// first touch journals the page's full image and the bracket keeps only where it lies, so its
    /// pre-images never hold more than the budget, and the commit reads them back for its deltas.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Storage] - Pre-images: a bracket changing ten times the pool of full pages spills past the budget and commits or rolls back")]
    [InlineData(true)]
    [InlineData(false)]
    public void Bracket_TouchingTenTimesThePoolOfFullPages_ShouldStayWithinTheBudget(bool commit)
    {
        // Arrange: 1,280 pages, each holding one 7,000-byte record, all imaged in this checkpoint
        // interval, so no first touch below needs an image of its own. Their copies
        // would fit the default budget. A budget of the pool's size (1 MiB) stands in for a
        // bracket larger than the default.
        var storage = MemoryStorage.Create(poolValue); // abandoned: a process crash
        storage.PreImageBudget = (long)poolValue * Page.Size;
        var rows = new List<(PageId PageId, int Slot)>();
        for (int batch = 0; batch < tenPools / 64; batch++)
        {
            using var transaction = storage.BeginTransaction();
            for (int i = 0; i < 64; i++)
            {
                rows.Add(storage.Insert(transaction, 7, Record(rows.Count, version: 0)));
            }

            transaction.Commit();
        }

        long spilledBefore = storage.SpilledPreImages;
        long budget = storage.PreImageBudget;

        // Act
        using (var transaction = storage.BeginTransaction())
        {
            for (int i = 0; i < rows.Count; i++)
            {
                storage.Update(transaction, rows[i].PageId, rows[i].Slot, Record(i, version: 1));
            }

            if (commit)
            {
                transaction.Commit();
            }
            else
            {
                transaction.Rollback();
            }
        }

        long spilled = storage.SpilledPreImages - spilledBefore;
        long peak = storage.PeakPreImageBytes;
        using var recovered = MemoryStorage.Open(storage.Capture(), poolValue);

        // Assert
        peak.ShouldBeLessThanOrEqualTo(budget);
        spilled.ShouldBeGreaterThan(tenPools - (budget / 7000));
        int version = commit ? 1 : 0;
        for (int i = 0; i < rows.Count; i += 37)
        {
            storage.ReadBytes(rows[i].PageId, rows[i].Slot).ShouldBe(Record(i, version), $"row {i} in memory");
            recovered.ReadBytes(rows[i].PageId, rows[i].Slot).ShouldBe(Record(i, version), $"row {i} recovered");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Sparse pages fit and idle copies are bounded")]
    [InlineData(false)]
    [InlineData(true)]
    public void Commit_SparsePages_ShouldLimitIdleBuffers(bool shrink)
    {
        // Copies of every page would exceed the budget after its table reserve.
        using var storage = MemoryStorage.Create(poolValue);
        var pages = new PageId[5000];
        using (var setup = storage.BeginTransaction())
        {
            for (int i = 0; i < pages.Length; i++)
            {
                using var handle = storage.AllocatePageForWrite(setup, PageType.Index);
                pages[i] = handle.Id;
            }
            setup.Commit();
        }

        // Act
        if (shrink) { storage.BufferPoolCapacity = 8192; }
        long budget = storage.PreImageBudget;
        int copies;
        using (var large = storage.BeginTransaction())
        {
            for (int i = 0; i < pages.Length; i++)
            {
                if (shrink && i == 4500) { storage.BufferPoolCapacity = poolValue; }
                storage.OpenPageForWrite(large, pages[i]).Dispose();
            }
            copies = large.PreImages.Values.Count(image => image.Copy is not null);
            copies.ShouldBeGreaterThanOrEqualTo(2350);
            if (shrink) { copies.ShouldBe(pages.Length); }
            else { copies.ShouldBeLessThan(pages.Length); }
            large.SpilledPreImages.ShouldBe(0);
            large.PreImageBytes.ShouldBeLessThanOrEqualTo(budget);
            large.Commit();
        }
        storage.RetainedPreImageBuffers.ShouldBe(1024);
        storage.Checkpoint();
        storage.RetainedPreImageBuffers.ShouldBe(1024);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Pre-images: a spilled pre-image reads back from the append buffer and from the journal file")]
    [InlineData(false)]
    [InlineData(true)]
    public void Rollback_SpilledPreImage_ShouldReadBackWhereverItsFrameIs(bool drained)
    {
        // Arrange: a budget of one byte spills every pre-image.
        using var storage = TornStorage.Create();
        var (pageId, slot) = storage.Insert("before");
        storage.PreImageBudget = 1;
        var transaction = storage.BeginTransaction();
        storage.Update(transaction, pageId, slot, "after!");
        if (drained)
        {
            storage.Log.Flush();
        }

        // Act
        transaction.Rollback();

        // Assert
        storage.SpilledPreImages.ShouldBe(1L);
        storage.Read(pageId, slot).ShouldBe("before");
        using var next = storage.BeginTransaction();
        storage.Update(next, pageId, slot, "again!");
        next.Commit();
        storage.Read(pageId, slot).ShouldBe("again!");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Pre-images: spilled locations charge the retained dictionary arrays")]
    public void RecordSpilledPreImage_GrowingTable_ShouldCountRetainedCapacity()
    {
        // Arrange an isolated table so the measurement excludes journal and pool allocations.
        using var storage = TornStorage.Create();
        var transaction = new StorageTransaction(storage, sequence: 1);
        const int count = 100_000;
        long largestGrowth = 0;

        // Act
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < count; i++)
        {
            var location = new StorageJournalLocation(i + 1, i * (long)Page.Size, Page.Size);
            long before = GC.GetAllocatedBytesForCurrentThread();
            transaction.RecordSpilledPreImage(i, location, allocationOwnerId: null);
            largestGrowth = Math.Max(largestGrowth, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        // Assert the last growth allocated the arrays still held by the table.
        transaction.SpilledPreImages.ShouldBe(count);
        transaction.PreImageBytes.ShouldBeGreaterThanOrEqualTo(largestGrowth);
        transaction.PreImageBytes.ShouldBeLessThan(allocated);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Pre-images: retrying a refused spill charges the retained table once")]
    public void RegisterTouch_RefusedSpillThenRetry_ShouldChargeTableOnce()
    {
        // Arrange a journal reader on the writer's thread so the first append fails.
        using var storage = TornStorage.Create();
        var (page, slot) = storage.Insert("before");
        storage.PreImageBudget = 1;
        using var transaction = storage.BeginTransaction();
        transaction.PreImageBytes.ShouldBe(0L);

        // Act
        using (var records = storage.Log.ReadSequential().GetEnumerator())
        {
            records.MoveNext().ShouldBeTrue();
            Should.Throw<InvalidOperationException>(() => storage.Update(transaction, page, slot, "after!"));
        }
        long reserved = storage.PreImageBytes;
        storage.Update(transaction, page, slot, "after!");
        long charged = storage.PreImageBytes;
        transaction.Rollback();

        // Assert
        reserved.ShouldBeGreaterThan(0L);
        charged.ShouldBe(reserved);
        charged.ShouldBe(transaction.PreImageBytes);
        transaction.SpilledPreImages.ShouldBe(1);
        storage.PreImageBytes.ShouldBe(0L);
        storage.Read(page, slot).ShouldBe("before");
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Pre-images: bookkeeping beyond the budget keeps spilling and releases all charges")]
    [InlineData(true)]
    [InlineData(false)]
    public void Bracket_SpillTableExceedsBudget_ShouldFinishAndReleaseCharges(bool commit)
    {
        // Arrange a budget that could keep a new allocation's runs on their own.
        using var storage = TornStorage.Create();
        long[] pages = storage.FillPages(8);
        storage.PreImageBudget = 768;
        using var transaction = storage.BeginTransaction();

        // Act
        foreach (long page in pages)
        {
            storage.Update(transaction, (PageId)page, 0, "changed");
        }
        long table = transaction.PreImageBytes;
        using (var allocated = storage.AllocatePageForWrite(transaction, PageType.Index))
        {
            allocated.MarkDirty();
        }
        long charged = storage.PreImageBytes;
        if (commit) { transaction.Commit(); }
        else { transaction.Rollback(); }

        // Assert
        table.ShouldBeGreaterThan(storage.PreImageBudget);
        charged.ShouldBe(transaction.PreImageBytes);
        charged.ShouldBeGreaterThanOrEqualTo(table);
        transaction.SpilledPreImages.ShouldBe(pages.Length + 1);
        storage.PreImageBytes.ShouldBe(0L);
        storage.ReadBytes((PageId)pages[0], 0).Length.ShouldBe(commit ? 7 : 7000);
    }

    private static byte[] Record(int row, int version)
    {
        var record = new byte[7000];
        new Random((row * 31) + version).NextBytes(record);
        return record;
    }

    private static void Fill(Span<byte> span, int seed)
    {
        var random = new Random(seed);
        for (int i = 0; i < span.Length; i++)
        {
            span[i] = (byte)random.Next(1, 256);
        }
    }

    /// <summary>
    /// A storage over memory streams. <see cref="Capture"/> takes what a process crash leaves: every
    /// byte written to either file, and nothing still in the journal's append buffer. Unlike the
    /// crash-simulation streams it does not copy a file per write, which ten pools' worth of pages
    /// would make take minutes.
    /// </summary>
    private sealed class MemoryStorage : Storage
    {
        private readonly MemoryStream _data;
        private readonly MemoryStream _journal;

        private MemoryStorage(MemoryStream data, MemoryStream journal, int pool)
            : base(
                StorageModel.Custom,
                new StorageStream(new SimulatedDurableFileHandle(data)),
                new StorageStream(new SimulatedDurableFileHandle(journal)),
                new StorageStream(new MemoryStream()),
                pool)
        {
            _data = data;
            _journal = journal;
        }

        public static MemoryStorage Create(int pool)
        {
            var storage = new MemoryStorage(new MemoryStream(), new MemoryStream(), pool);
            storage.InitializeNew((Name)"pre-images");
            return storage;
        }

        public static MemoryStorage Open((byte[] Data, byte[] Journal) images, int pool)
        {
            var data = new MemoryStream();
            data.Write(images.Data);
            var journal = new MemoryStream();
            journal.Write(images.Journal);
            var storage = new MemoryStorage(data, journal, pool);
            storage.OpenExisting();
            return storage;
        }

        public (byte[] Data, byte[] Journal) Capture() => (_data.ToArray(), _journal.ToArray());

        public (PageId PageId, int SlotIndex) Insert(StorageTransaction transaction, ulong owner, byte[] record)
            => InsertRecord(transaction, owner, record);

        public void Update(StorageTransaction transaction, PageId pageId, int slotIndex, byte[] record)
            => UpdateRecord(transaction, pageId, slotIndex, record);

        public byte[] ReadBytes(PageId pageId, int slotIndex) => ReadRecord(pageId, slotIndex).ToArray();

        public unsafe byte[] PageBytes(PageId pageId)
        {
            using var handle = PageManager.GetPage(pageId);
            return new ReadOnlySpan<byte>(handle.Page.Pointer, Page.Size).ToArray();
        }
    }
}
