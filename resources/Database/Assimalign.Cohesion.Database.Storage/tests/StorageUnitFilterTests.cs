using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// The filtered owner scan: the filter reads confirmed copies of each record's first bytes, and a
/// record it refuses is neither copied nor returned.
/// </summary>
[Collection(StorageRaceCollection.Name)]
public sealed class StorageUnitFilterTests
{
    private const ulong owner = 1524;
    private const int length = 64;

    [Fact(DisplayName = "Cohesion Test [Storage] - Filtered scan: Should return the admitted records and offer each record's first bytes once")]
    public void MoveNext_Filter_ShouldReturnOnlyTheAdmittedRecords()
    {
        // Arrange: one record is shorter than the prefix, and one slot is deleted.
        using var storage = TornStorage.Create();
        var locations = Seed(storage, [Filled(1), Filled(2), [3, 3], Filled(4), Filled(5)]);
        Seed(storage, [Filled(9)], owner + 1);
        using (var transaction = storage.BeginTransaction())
        {
            storage.Delete(transaction, locations[3].PageId, locations[3].SlotIndex);
            transaction.Commit();
        }

        var offered = new List<byte[]>();

        // Act
        using var scan = storage.GetUnitIterator(owner, prefixLength: 4, prefix =>
        {
            offered.Add(prefix.ToArray());
            return prefix[0] is 2 or 3;
        });
        var returned = Drain(scan);

        // Assert
        offered.ShouldBe([[1, 1, 1, 1], [2, 2, 2, 2], [3, 3], [5, 5, 5, 5]]);
        returned.Select(unit => (unit.PageId, unit.SlotIndex)).ShouldBe([locations[1], locations[2]]);
        returned[0].Data.ToArray().ShouldBe(Filled(2));
        returned[1].Data.ToArray().ShouldBe([3, 3]);
        scan.Current.PageId.ShouldBe(default);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Filtered scan: Should copy no record that the filter refuses")]
    public void MoveNext_RefusedRecords_ShouldAllocateNothingForThem()
    {
        // Arrange
        using var storage = TornStorage.Create(poolCapacity: 64);
        Seed(storage, Enumerable.Range(0, 400).Select(_ => new byte[500]));
        storage.GetOwnerPages(owner).Count.ShouldBeGreaterThan(20);
        int offered = 0;
        using var scan = storage.GetUnitIterator(owner, prefixLength: 16, _ => { offered++; return false; });
        scan.MoveNext().ShouldBeFalse();
        scan.Reset();

        // Act: every page is resident, so only the walk itself can allocate.
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool moved = scan.MoveNext();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert: a page costs its handle. A record would have cost 500 bytes and more.
        moved.ShouldBeFalse();
        offered.ShouldBe(800);
        allocated.ShouldBeLessThan(400 * 50);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Filtered scan: Should never show the filter bytes that a write overlapped")]
    public void MoveNext_WriteBetweenPrefixCopyAndConfirmation_ShouldOfferTheConfirmedBytes()
    {
        // Arrange: the write lands after the first record's prefix was copied.
        using var storage = TornStorage.Create();
        var locations = Seed(storage, [Filled(1), Filled(2)]);
        using var pin = storage.PageManager.GetPage(locations[0].PageId);
        int confirmations = 0;
        pin.Entry.ReadCopied = () =>
        {
            if (++confirmations == 1) { Rewrite(storage, locations[0], Filled(7)); }
        };
        var offered = new List<byte>();

        // Act
        List<StorageUnit> returned;
        try
        {
            using var scan = storage.GetUnitIterator(owner, prefixLength: 8, prefix => { offered.Add(prefix[0]); return true; });
            returned = Drain(scan);
        }
        finally { pin.Entry.ReadCopied = null; }

        // Assert
        offered.ShouldBe([(byte)7, (byte)2]);
        returned.Select(unit => unit.Data.Span[0]).ShouldBe([(byte)7, (byte)2]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Filtered scan: Should repeat an admitted record after an overlapping write, and no refused one")]
    public void MoveNext_WriteBetweenRecordCopyAndConfirmation_ShouldOfferOnlyTheAdmittedRecordAgain()
    {
        // Arrange: the third confirmation is the one of the second record's whole copy.
        using var storage = TornStorage.Create();
        var locations = Seed(storage, [Filled(1), Filled(2), Filled(3)]);
        using var pin = storage.PageManager.GetPage(locations[0].PageId);
        int confirmations = 0;
        pin.Entry.ReadCopied = () =>
        {
            if (++confirmations == 3) { Rewrite(storage, locations[1], Filled(8)); }
        };
        var offered = new List<byte>();

        // Act
        List<StorageUnit> returned;
        try
        {
            using var scan = storage.GetUnitIterator(owner, prefixLength: 8, prefix => { offered.Add(prefix[0]); return prefix[0] != 1; });
            returned = Drain(scan);
        }
        finally { pin.Entry.ReadCopied = null; }

        // Assert
        offered.ShouldBe([(byte)1, (byte)2, (byte)8, (byte)3]);
        returned.Select(unit => unit.Data.ToArray()).ShouldBe([Filled(8), Filled(3)]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Filtered scan: Should end the move with the filter's exception and release the page on disposal")]
    public void MoveNext_FilterThrows_ShouldPropagateAndReleaseThePage()
    {
        // Arrange
        using var storage = TornStorage.Create();
        var locations = Seed(storage, [Filled(1), Filled(2)]);
        using var pin = storage.PageManager.GetPage(locations[0].PageId);
        var scan = storage.GetUnitIterator(owner, prefixLength: 8, prefix => prefix[0] == 2
            ? throw new OperationCanceledException()
            : false);

        // Act
        Should.Throw<OperationCanceledException>(() => scan.MoveNext());
        int held = pin.PinCount;
        scan.Dispose();

        // Assert
        held.ShouldBe(2);
        pin.PinCount.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Filtered scan: Should refuse an empty or oversized prefix and a missing filter")]
    public void GetUnitIterator_InvalidFilterArguments_ShouldThrow()
    {
        // Arrange
        using var storage = TornStorage.Create();

        // Act
        var empty = Should.Throw<ArgumentOutOfRangeException>(() => storage.GetUnitIterator(owner, 0, _ => true));
        var oversized = Should.Throw<ArgumentOutOfRangeException>(() => storage.GetUnitIterator(owner, 257, _ => true));
        var missing = Should.Throw<ArgumentNullException>(() => storage.GetUnitIterator(owner, 8, null!));

        // Assert
        empty.ParamName.ShouldBe("prefixLength");
        oversized.ParamName.ShouldBe("prefixLength");
        missing.ParamName.ShouldBe("filter");
    }

    private static byte[] Filled(byte value) => Enumerable.Repeat(value, length).ToArray();

    private static List<StorageUnit> Drain(StorageUnitIterator scan)
    {
        var units = new List<StorageUnit>();
        while (scan.MoveNext())
        {
            units.Add(scan.Current);
        }

        return units;
    }

    private static List<(PageId PageId, int SlotIndex)> Seed(TornStorage storage, IEnumerable<byte[]> records, ulong ownerId = owner)
    {
        using var transaction = storage.BeginTransaction();
        var locations = records.Select(record => storage.Insert(transaction, ownerId, record)).ToList();
        transaction.Commit();
        return locations;
    }

    private static void Rewrite(TornStorage storage, (PageId PageId, int SlotIndex) location, byte[] record)
    {
        using var transaction = storage.BeginTransaction();
        storage.Update(transaction, location.PageId, location.SlotIndex, record);
        transaction.Commit();
    }
}
