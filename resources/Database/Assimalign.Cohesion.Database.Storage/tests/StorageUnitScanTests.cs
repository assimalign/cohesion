using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

[Collection(StorageRaceCollection.Name)]
public sealed class StorageUnitScanTests
{
    private const ulong owner = 721;

    [Fact(DisplayName = "Cohesion Test [Storage] - Scan random records in iterator order")]
    public void MoveNext_RandomPages_ShouldMatchTheFilteredIterator()
    {
        const int seed = 91725;
        var random = new Random(seed);
        using var storage = TornStorage.Create(poolCapacity: 4);
        using (var transaction = storage.BeginTransaction())
        {
            for (int i = 0; i < 1000; i++)
            {
                byte[] data = new byte[random.Next(1, 512)];
                random.NextBytes(data);
                var row = storage.Insert(transaction, i % 8 == 0 ? owner + 1 : owner, data);
                if (i % 7 == 0) { storage.Delete(transaction, row.PageId, row.SlotIndex); }
            }
            transaction.Commit();
        }

        var expected = new List<byte[]>();
        var offered = new List<byte[]>();
        using var iterator = storage.GetUnitIterator(owner, 32, bytes =>
        {
            expected.Add(bytes.ToArray());
            return bytes[0] < 128;
        });
        using var scan = storage.GetUnitScan(owner, 32, bytes =>
        {
            offered.Add(bytes.ToArray());
            return bytes[0] < 128;
        });

        while (iterator.MoveNext())
        {
            scan.MoveNext().ShouldBeTrue($"seed {seed}");
            scan.Current.ToArray().ShouldBe(iterator.Current.Data.ToArray(), $"seed {seed}");
            scan.PageId.ShouldBe(iterator.Current.PageId, $"seed {seed}");
            scan.SlotIndex.ShouldBe(iterator.Current.SlotIndex, $"seed {seed}");
        }
        scan.MoveNext().ShouldBeFalse($"seed {seed}");
        offered.ShouldBe(expected, $"seed {seed}");
        scan.PagesVisited.ShouldBe(iterator.PagesVisited);
        scan.Current.IsEmpty.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A scan keeps its list and skips reused pages")]
    public void MoveNext_OwnerChanges_ShouldCheckTheOwnerAndRefreshOnlyFutureScans()
    {
        using var storage = TornStorage.Create();
        long first = storage.FillPages(1, owner).Single();
        using var stale = storage.GetUnitScan(owner);
        long second = storage.FillPages(1, owner).Single();
        using var both = storage.GetUnitScan(owner);

        storage.FreeAll([first]);
        storage.FillPages(1, owner + 1).Single().ShouldBe(first);
        using var fresh = storage.GetUnitScan(owner);

        stale.MoveNext().ShouldBeFalse();
        stale.PagesVisited.ShouldBe(1);
        both.MoveNext().ShouldBeTrue();
        both.PageId.ShouldBe((PageId)second);
        both.PagesVisited.ShouldBe(2);
        fresh.MoveNext().ShouldBeTrue();
        fresh.PageId.ShouldBe((PageId)second);
        fresh.PagesVisited.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A scan retries after a write and rollback")]
    public async Task MoveNext_RollbackAcrossConfirmation_ShouldFilterOnlyTheConfirmedPage()
    {
        using var storage = TornStorage.Create();
        PageId page = Pair(storage);
        using var pin = storage.PageManager.GetPage(page);
        using var copied = new ManualResetEventSlim();
        using var restored = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(30);
        int copies = 0;
        var prefixes = new List<byte>();
        using var scan = storage.GetUnitScan(owner, 1, bytes =>
        {
            prefixes.Add(bytes[0]);
            return true;
        });

        try
        {
            using var transaction = storage.BeginTransaction();
            storage.Update(transaction, page, 0, [99]);
            storage.Delete(transaction, page, 1);
            storage.Insert(transaction, owner, [77]);
            pin.Entry.ReadCopied = () =>
            {
                if (++copies == 1)
                {
                    copied.Set();
                    restored.Wait(timeout).ShouldBeTrue();
                }
            };
            var reader = DedicatedTestTask.Run(() =>
            {
                try { while (scan.MoveNext()) { } }
                finally { copied.Set(); }
            });
            try
            {
                copied.Wait(timeout).ShouldBeTrue();
                transaction.Rollback();
            }
            finally { restored.Set(); }
            await reader.WaitAsync(timeout);
        }
        finally { pin.Entry.ReadCopied = null; }

        prefixes.ShouldBe([(byte)1, (byte)2]);
        copies.ShouldBe(2);
        scan.PagesVisited.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A scan drops the pin and keeps the image")]
    public void MoveNext_WriterBetweenRecords_ShouldKeepOneUnpinnedCopy()
    {
        using var storage = TornStorage.Create();
        PageId page = Pair(storage);
        using var pin = storage.PageManager.GetPage(page);
        using var scan = storage.GetUnitScan(owner, 1, bytes =>
        {
            pin.PinCount.ShouldBe(1);
            return true;
        });

        scan.MoveNext().ShouldBeTrue();
        pin.PinCount.ShouldBe(1);
        using (var transaction = storage.BeginTransaction())
        {
            storage.Update(transaction, page, 1, [99]);
            transaction.Commit();
        }

        scan.MoveNext().ShouldBeTrue();
        scan.Current.Span[0].ShouldBe((byte)2);
        storage.ReadBytes(page, 1)[0].ShouldBe((byte)99);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A scan reports slot damage in order")]
    public unsafe void MoveNext_DamagedSecondSlot_ShouldMatchTheIteratorAtThatSlot()
    {
        using var storage = TornStorage.Create();
        PageId page = Pair(storage);
        using var transaction = storage.BeginTransaction();
        using (var write = storage.OpenPageForWrite(transaction, page))
        {
            var slots = (PageSlot*)(write.Page.Pointer + Page.Size);
            slots[-2].Offset = 0;
            write.MarkDirty();
        }
        using var iterator = storage.GetUnitIterator(owner);
        using var scan = storage.GetUnitScan(owner);

        iterator.MoveNext().ShouldBeTrue();
        scan.MoveNext().ShouldBeTrue();
        var expected = Should.Throw<StorageCorruptionException>(() => iterator.MoveNext());
        var actual = Should.Throw<StorageCorruptionException>(() => scan.MoveNext());

        actual.Message.ShouldBe(expected.Message);
        actual.PageId.ShouldBe(page);
        transaction.Rollback();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A scan checks cancellation inside a page")]
    public void MoveNext_RefusedPrefixes_ShouldStopWithin256Slots()
    {
        using var storage = TornStorage.Create();
        using (var transaction = storage.BeginTransaction())
        {
            for (int i = 0; i < 600; i++) { storage.Insert(transaction, owner, [1]); }
            transaction.Commit();
        }
        using var stop = new CancellationTokenSource();
        int offered = 0;
        using var scan = storage.GetUnitScan(owner, 1, _ =>
        {
            if (++offered == 1) { stop.Cancel(); }
            return false;
        }, stop.Token);

        Should.Throw<OperationCanceledException>(() => scan.MoveNext());
        offered.ShouldBeInRange(1, 256);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Resident scan allocation stays flat")]
    public void GetUnitScan_WarmPages_ShouldAllocateTheSameForOneAndManyPages()
    {
        using var storage = TornStorage.Create(poolCapacity: 64);
        storage.FillPages(1, owner);
        storage.FillPages(32, owner + 1);

        long Cost(ulong id)
        {
            long minimum = long.MaxValue;
            for (int i = 0; i < 8; i++)
            {
                long start = GC.GetAllocatedBytesForCurrentThread();
                using (var scan = storage.GetUnitScan(id))
                {
                    while (scan.MoveNext()) { }
                }
                minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - start);
            }
            return minimum;
        }

        Cost(owner + 1).ShouldBe(Cost(owner));
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A scan reports an impossible slot count")]
    public unsafe void MoveNext_DamagedSlotCount_ShouldMatchTheIterator()
    {
        using var storage = TornStorage.Create();
        PageId page = Pair(storage);
        using var transaction = storage.BeginTransaction();
        using (var write = storage.OpenPageForWrite(transaction, page))
        {
            ((Page.Header*)write.Page.Pointer)->SlotCount = ushort.MaxValue;
            write.MarkDirty();
        }
        using var iterator = storage.GetUnitIterator(owner);
        using var scan = storage.GetUnitScan(owner);

        var expected = Should.Throw<StorageCorruptionException>(() => iterator.MoveNext());
        var actual = Should.Throw<StorageCorruptionException>(() => scan.MoveNext());

        actual.Message.ShouldBe(expected.Message);
        actual.PageId.ShouldBe(page);
        transaction.Rollback();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A scan skips a page that was freed")]
    public void MoveNext_FreedPage_ShouldSkipItWithoutAPin()
    {
        using var storage = TornStorage.Create();
        long[] pages = storage.FillPages(3, owner);
        using var scan = storage.GetUnitScan(owner);
        storage.FreeAll([pages[1]]);

        var read = new List<PageId>();
        while (scan.MoveNext()) { read.Add(scan.PageId); }

        read.ShouldBe([(PageId)pages[0], (PageId)pages[2]]);
        scan.PagesVisited.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A scan skips a page that became an index page")]
    public unsafe void MoveNext_PageReusedForAnIndex_ShouldSkipIt()
    {
        using var storage = TornStorage.Create();
        long page = storage.FillPages(1, owner).Single();
        using var scan = storage.GetUnitScan(owner);
        storage.FreeAll([page]);
        using var transaction = storage.BeginTransaction();
        using (var index = storage.AllocatePageForWrite(transaction, PageType.Index, owner))
        {
            index.Id.ShouldBe((PageId)page);
            ((Page.Header*)index.Page.Pointer)->SlotCount = 1;
            new Span<byte>(index.Page.Pointer + Page.HeaderSize, Page.Size - Page.HeaderSize).Fill(0xff);
            index.MarkDirty();
        }
        transaction.Commit();

        scan.MoveNext().ShouldBeFalse();
        scan.PagesVisited.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A scan checks cancellation at each page")]
    public void MoveNext_CancelledBetweenPages_ShouldStopBeforeTheNextPage()
    {
        using var storage = TornStorage.Create();
        storage.FillPages(3, owner);
        using var stop = new CancellationTokenSource();
        using var scan = storage.GetUnitScan(owner, stop.Token);
        scan.MoveNext().ShouldBeTrue();

        stop.Cancel();

        Should.Throw<OperationCanceledException>(() => scan.MoveNext());
        scan.PagesVisited.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A disposed scan gives no record")]
    public void Dispose_AfterARecord_ShouldEndTheScan()
    {
        using var storage = TornStorage.Create();
        Pair(storage);
        var scan = storage.GetUnitScan(owner);
        scan.MoveNext().ShouldBeTrue();

        scan.Dispose();
        scan.Dispose();

        scan.Current.IsEmpty.ShouldBeTrue();
        Should.Throw<ObjectDisposedException>(() => scan.MoveNext());
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A scan refuses a prefix that it cannot offer")]
    public void GetUnitScan_BadPrefix_ShouldRefuse()
    {
        using var storage = TornStorage.Create();

        Should.Throw<ArgumentOutOfRangeException>(() => storage.GetUnitScan(owner, 0, static _ => true));
        Should.Throw<ArgumentOutOfRangeException>(() => storage.GetUnitScan(owner, 257, static _ => true));
        Should.Throw<ArgumentNullException>(() => storage.GetUnitScan(owner, 1, null!));
    }

    private static PageId Pair(TornStorage storage)
    {
        using var transaction = storage.BeginTransaction();
        var first = storage.Insert(transaction, owner, [1]);
        storage.Insert(transaction, owner, [2]).PageId.ShouldBe(first.PageId);
        transaction.Commit();
        return first.PageId;
    }
}
