using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Storage.Tests;

public sealed class StorageFreeSpaceMapTests
{
    [Theory(DisplayName = "Cohesion Test [Storage] - Free map: negative page identities are never allocated (found during #1365)")]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public void IsAllocated_NegativeIdentity_ShouldRejectItInEveryAllocationCheck(long value)
    {
        // Arrange
        var map = new StorageFreeSpaceMap();
        map.Allocate().ShouldBe((PageId)0L);
        var page = (PageId)value;

        // Act / Assert
        map.IsAllocated(page).ShouldBeFalse();
        map.TryGetAllocationGeneration(page, out _).ShouldBeFalse();
        map.IsAllocationCurrent(page, 0).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Free map: freeing a negative identity cannot poison the next allocation (found during #1365)")]
    public void Free_NegativeIdentity_ShouldRefuseItAndKeepTheAllocatorUnchanged()
    {
        // Arrange
        var map = new StorageFreeSpaceMap();
        map.Allocate().ShouldBe((PageId)0L);
        long before = map.TotalPageCount;

        // Act: observe the next real allocation even if the invalid free was accepted.
        var failure = Record.Exception(() => map.Free((PageId)(-1L)));
        var next = map.Allocate();

        // Assert
        next.ShouldBe((PageId)1L);
        failure.ShouldBeOfType<StorageIOException>();
        map.FreePageCount.ShouldBe(0);
        map.TotalPageCount.ShouldBe(before + 1);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Free map: the allocation checks answer from the range, the free list and the reservations after every change")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void IsAllocated_RandomChanges_ShouldMatchModel(int seed)
    {
        // Arrange
        var random = new Random(seed);
        var map = new StorageFreeSpaceMap();
        var free = new Queue<long>();
        var isFree = new HashSet<long>();
        var reserved = new HashSet<long>();
        long next = 0;

        for (int step = 0; step < 20_000; step++)
        {
            // Act
            long touched;
            switch (random.Next(20))
            {
                case < 5:
                    touched = (long)map.Allocate();
                    touched.ShouldBe(Take());
                    break;
                case < 9:
                    touched = (long)map.Reserve();
                    touched.ShouldBe(Take());
                    reserved.Add(touched);
                    break;
                case < 13:
                    // Publishing a page that is not reserved changes nothing.
                    touched = random.Next(4) == 0 || reserved.Count == 0 ? random.NextInt64(next + 2) : reserved.ElementAt(random.Next(reserved.Count));
                    map.Publish((PageId)touched);
                    reserved.Remove(touched);
                    break;
                case < 18 when next > 0:
                    touched = random.NextInt64(next);
                    map.Free((PageId)touched);
                    reserved.Remove(touched);
                    if (isFree.Add(touched)) { free.Enqueue(touched); }
                    break;
                case 18:
                    // Reopening marks pages in order, and a mark may pass over some.
                    touched = next + random.Next(200);
                    map.MarkAllocated((PageId)touched);
                    next = touched + 1;
                    break;
                default:
                    touched = next + random.Next(3);
                    map.MarkFree((PageId)touched);
                    next = touched + 1;
                    isFree.Add(touched);
                    free.Enqueue(touched);
                    break;
            }

            // Assert
            ShouldMatch(touched);
            ShouldMatch(random.NextInt64(-2, next + 200));
            if (step % 1_000 == 0)
            {
                for (long id = -1; id < next + 70; id++) { ShouldMatch(id); }
            }
        }

        map.TotalPageCount.ShouldBe(next);
        map.FreePageCount.ShouldBe(isFree.Count);

        long Take()
        {
            if (!free.TryDequeue(out long id)) { return next++; }
            isFree.Remove(id);
            return id;
        }

        void ShouldMatch(long id)
        {
            bool expected = id >= 0 && id < next && !isFree.Contains(id) && !reserved.Contains(id);
            map.IsAllocated((PageId)id).ShouldBe(expected);
            map.TryGetAllocationGeneration((PageId)id, out long generation).ShouldBe(expected);
            map.IsAllocationCurrent((PageId)id, generation).ShouldBe(expected);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Free map: marking a free page as allocated takes it off the free list")]
    public void MarkAllocated_FreePage_ShouldNotHandItOutAgain()
    {
        // Arrange
        var map = new StorageFreeSpaceMap();
        map.MarkFree((PageId)3L);

        // Act
        map.MarkAllocated((PageId)3L);

        // Assert
        map.IsAllocated((PageId)3L).ShouldBeTrue();
        map.Allocate().ShouldBe((PageId)4L);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Free map: the allocation check never answers from before a finished change while two threads free, take and extend")]
    public async Task IsAllocated_WhilePagesChange_ShouldSeeEachFinishedChangeAsync()
    {
        for (int round = 0; round < 15; round++)
        {
            // Arrange: the thread that holds a page writes what the check must answer, and marks the
            // page as changing before each change. The low two bits are the answer, the rest a count.
            const int changing = 0, refused = 1, allowed = 2, pages = 1 << 17;
            var map = new StorageFreeSpaceMap();
            int[] expected = new int[pages];
            int running = 2;
            long confirmed = 0;
            using var start = new Barrier(4);
            using var ceiling = new CancellationTokenSource(TimeSpan.FromMinutes(1));

            // Act
            var changers = Enumerable.Range(0, 2).Select(index => Start(() =>
            {
                var random = new Random((round * 10) + index);
                var held = new List<long>();
                try
                {
                    start.SignalAndWait();
                    for (int step = 0; step < 40_000; step++)
                    {
                        if (held.Count > 0 && random.Next(100) < 35)
                        {
                            int at = random.Next(held.Count);
                            long page = held[at];
                            held[at] = held[^1];
                            held.RemoveAt(held.Count - 1);
                            Expect(page, changing);
                            map.Free((PageId)page);
                        }
                        else
                        {
                            long page = (long)map.Reserve();
                            Expect(page, refused);
                            Expect(page, changing);
                            map.Publish((PageId)page);
                            Expect(page, allowed);
                            held.Add(page);
                        }
                    }
                }
                finally { Interlocked.Decrement(ref running); }
            })).ToArray();
            var checkers = Enumerable.Range(0, 2).Select(index => Start(() =>
            {
                var random = new Random((round * 10) + 5 + index);
                start.SignalAndWait();
                do
                {
                    long page = random.NextInt64(Math.Min(map.TotalPageCount + 1, pages));
                    int before = Volatile.Read(ref expected[page]);
                    bool answer = map.IsAllocated((PageId)page);
                    Interlocked.MemoryBarrier();
                    if ((before & 3) == changing || Volatile.Read(ref expected[page]) != before) { continue; }

                    answer.ShouldBe((before & 3) == allowed);
                    Interlocked.Increment(ref confirmed);
                }
                while (Volatile.Read(ref running) > 0 || (Volatile.Read(ref confirmed) == 0 && !ceiling.IsCancellationRequested));
            })).ToArray();
            await Task.WhenAll([.. changers, .. checkers]).WaitAsync(TimeSpan.FromMinutes(1));

            // Assert
            confirmed.ShouldBeGreaterThan(0);

            void Expect(long page, int answer) => Interlocked.Exchange(ref expected[page], (((expected[page] >> 2) + 1) << 2) | answer);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Free map: a page stays allocated for a check beside a thread that lets the map grow")]
    public async Task IsAllocated_WhileTheMapGrows_ShouldKeepTheEarlierPagesAsync()
    {
        for (int round = 0; round < 5; round++)
        {
            // Arrange
            var map = new StorageFreeSpaceMap();
            var page = map.Allocate();
            bool grown = false;
            long lost = 0;
            using var start = new Barrier(3);

            // Act: the copy of a long map takes long enough for a check to fall into it.
            var checkers = Enumerable.Range(0, 2).Select(_ => Start(() =>
            {
                start.SignalAndWait();
                while (!Volatile.Read(ref grown))
                {
                    if (!map.IsAllocated(page)) { Interlocked.Increment(ref lost); }
                }
            })).ToArray();
            var grower = Start(() =>
            {
                start.SignalAndWait();
                map.MarkAllocated((PageId)(1L << 22));
                Volatile.Write(ref grown, true);
            });
            await Task.WhenAll([grower, .. checkers]).WaitAsync(TimeSpan.FromMinutes(1));

            // Assert
            lost.ShouldBe(0);
            map.IsAllocated((PageId)(1L << 22)).ShouldBeTrue();
        }
    }

    private static Task Start(Action action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
