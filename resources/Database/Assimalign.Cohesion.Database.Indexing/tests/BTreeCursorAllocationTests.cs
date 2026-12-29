using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

/// <summary>Deterministic allocation and page-work bounds for short consumption of wide ranges.</summary>
[Collection(TimingCollection.Name)]
public sealed class BTreeCursorAllocationTests
{
    private readonly ITestOutputHelper _output;

    /// <summary>Creates the measurement fixture.</summary>
    /// <param name="output">The test output receiving local measurements.</param>
    public BTreeCursorAllocationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Cursor: ten results from a million keys require bounded allocation (#1542)")]
    public async Task OpenCursor_MillionKeysAndTenResults_ShouldAllocateOneBatch()
    {
        // Arrange: committed build stamps, with bounded physical write brackets.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_cursor_allocation"));
        await harness.CommitAsync(setup);
        for (int first = 0; first < 1_000_000; first += 10_000)
        {
            using var build = harness.Storage.BeginTransaction();
            for (int i = first; i < first + 10_000; i++)
            {
                await index.InsertVersionAsync(build, IndexKey.FromInt64(i), (ulong)i, setup.Sequence, TransactionSequence.None);
            }
            build.Commit();
        }
        var reader = await harness.Manager.BeginAsync();
        var smallRange = new IndexKeyRange(null, IndexKey.FromInt64(10_000));
        Measure(index, reader.Snapshot, smallRange);
        Measure(index, reader.Snapshot, IndexKeyRange.All);

        // Act: minimum of three rounds excludes collection and instrumentation noise.
        long small = long.MaxValue;
        long large = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            small = Math.Min(small, Measure(index, reader.Snapshot, smallRange));
            large = Math.Min(large, Measure(index, reader.Snapshot, IndexKeyRange.All));
        }

        // Assert
        _output.WriteLine($"10 results: 10,000-key range = {small:N0} bytes; 1,000,000-key range = {large:N0} bytes.");
        large.ShouldBeLessThan(20_000);
        large.ShouldBeLessThanOrEqualTo(small + 1_024);

        foreach (bool reverse in new[] { false, true })
        {
            await using var cursor = index.OpenCursor(reader.Snapshot, IndexKeyRange.All, reverse);
            cursor.PagesVisited.ShouldBe(0);
            cursor.EntriesExamined.ShouldBe(0);
            for (int i = 0; i < 10; i++)
            {
                (await cursor.MoveNextAsync(CancellationToken.None)).ShouldBeTrue();
                cursor.CurrentEntryReference.ShouldBe(reverse ? 999_999UL - (ulong)i : (ulong)i);
            }
            // Two height-three descents. The short last leaf sends the reverse batch to its neighbor.
            cursor.PagesVisited.ShouldBe(reverse ? 7 : 6);
            cursor.EntriesExamined.ShouldBe(BTreeCursor.BatchSize + 1);
            _output.WriteLine($"{(reverse ? "reverse" : "forward")}: {cursor.PagesVisited} page visits, {cursor.EntriesExamined} examined entries.");
        }
        await harness.Manager.CommitAsync(reader);
    }

#if !DEBUG
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Cursor: whole rows have exact probe, ten-key and scan allocations")]
    [InlineData(98, 544, 1864, 160328)]
    [InlineData(1008, 1448, 11264, 1443096)]
    public async Task OpenCursor_WholeRows_ShouldAllocateOnlyOwnedSlices(int size, long one, long ten, long all)
    {
        // Warm the tree and the measuring method. Keep every page resident.
        const int rows = 1400;
        await using var harness = new IndexTestHarness();
        harness.Storage.BufferPoolCapacity = 512;
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("rows"));
        var payload = new byte[size];
        for (int i = 0; i < rows; i++)
        {
            await tree.InsertAsync(setup, IndexKey.FromInt64(i), (ulong)i, payload);
        }
        await harness.CommitAsync(setup);
        var snapshot = BTreePayloadTests.Snapshot();
        var measured = new long[3];
        int position = 0;
        foreach (int width in new[] { 1, 10, rows })
        {
            var range = width == rows ? IndexKeyRange.All
                : new IndexKeyRange(IndexKey.FromInt64(0), IndexKey.FromInt64(width - 1), true, true);
            long best = long.MaxValue;
            for (int round = 0; round <= 3; round++)
            {
                long sum = 0;
                long start = GC.GetAllocatedBytesForCurrentThread();
                var cursor = tree.OpenCursor(snapshot, range);
                while (await cursor.MoveNextAsync())
                {
                    sum += cursor.CurrentKey.Length + cursor.CurrentPayload.Length + (long)cursor.CurrentEntryReference;
                }
                await cursor.DisposeAsync();
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                sum.ShouldBe(width * (8 + size) + width * (width - 1L) / 2);
                if (round > 0) { best = Math.Min(best, allocated); }
            }
            measured[position++] = best;
        }
        _output.WriteLine($"Payload {size}, allocated {string.Join(", ", measured)} bytes");
        measured.ShouldBe([one, ten, all]);
    }
#endif

    private static long Measure(BTreeIndex index, TransactionSnapshot snapshot, IndexKeyRange range)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var cursor = index.OpenCursor(snapshot, range);
        try
        {
            for (int i = 0; i < 10; i++)
            {
                cursor.MoveNextAsync(CancellationToken.None).GetAwaiter().GetResult().ShouldBeTrue();
                cursor.CurrentEntryReference.ShouldBe((ulong)i);
                cursor.CurrentPayload.IsEmpty.ShouldBeTrue();
            }
            cursor.HasPayloadStorage.ShouldBeFalse();
        }
        finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
