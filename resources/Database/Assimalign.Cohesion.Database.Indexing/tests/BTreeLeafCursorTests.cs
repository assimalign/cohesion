using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class BTreeLeafCursorTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Cursor: probe, short batch and whole leaves stop exactly at the range")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveNextAsync_RangeEnd_ShouldTakeWholeLeaves(bool reverse)
    {
        // 59 entries per leaf, with ten full leaves. The second batch leaves
        // 53 entries in its last leaf. The third takes those and one more leaf.
        await using var harness = new IndexTestHarness();
        var tree = await LoadAsync(harness, 590, 98);
        foreach (int length in new[] { 170, 177, 178, 590 })
        {
            int low = reverse ? 590 - length : 0;
            int high = low + length - 1;
            var range = new IndexKeyRange(IndexKey.FromInt64(low), IndexKey.FromInt64(high), true, true);
            await using var cursor = tree.OpenCursor(BTreePayloadTests.Snapshot(), range, reverse);
            var batches = new List<int>();
            int descents = 0;
            cursor.BatchRead = () =>
            {
                batches.Add(cursor.Count);
                descents.ShouldBe(batches.Count);
            };
            int seen = 0;
            try
            {
                BTreeIndex.DescentStarted = () => descents++;
                while (await cursor.MoveNextAsync())
                {
                    cursor.CurrentEntryReference.ShouldBe((ulong)(reverse ? high - seen : low + seen));
                    seen++;
                }
            }
            finally { BTreeIndex.DescentStarted = null; }

            seen.ShouldBe(length);
            cursor.EntriesExamined.ShouldBe(length);
            cursor.Completed.ShouldBeTrue();
            int[] expected = length switch
            {
                170 => [1, 64, 105],
                177 => [1, 64, 112],
                178 => [1, 64, 112, 1],
                _ => [1, 64, 112, 118, 118, 118, 59],
            };
            batches.ShouldBe(expected);
        }

        // A point right at a leaf boundary must also finish on its probe.
        var point = IndexKey.FromInt64(reverse ? 59 : 58);
        await using var exact = tree.OpenCursor(BTreePayloadTests.Snapshot(), new(point, point, true, true), reverse);
        (await exact.MoveNextAsync()).ShouldBeTrue();
        exact.Completed.ShouldBeTrue();
        (await exact.MoveNextAsync()).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Cursor: wide batches own an exact array per leaf and retain every slice")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveNextAsync_WideRows_ShouldShareOneOwnedArrayPerLeaf(bool reverse)
    {
        await using var harness = new IndexTestHarness();
        var tree = await LoadAsync(harness, 140, 1008);
        var cursor = tree.OpenCursor(BTreePayloadTests.Snapshot(), IndexKeyRange.All, reverse);
        var batches = new List<int>();
        cursor.BatchRead = () => batches.Add(cursor.Count);
        var saved = new List<(IndexKey Key, ReadOnlyMemory<byte> Payload)>();
        var arrays = new HashSet<byte[]>();
        byte[]? previous = null;
        while (await cursor.MoveNextAsync())
        {
            int i = saved.Count;
            var key = cursor.CurrentKey;
            var payload = cursor.CurrentPayload;
            MemoryMarshal.TryGetArray(key.Encoded, out var k).ShouldBeTrue();
            MemoryMarshal.TryGetArray(payload, out var p).ShouldBeTrue();
            k.Array.ShouldBeSameAs(p.Array);
            int offset = i < 7 && i > 0 ? i - 1 : i % 7;
            k.Offset.ShouldBe(offset * 1016);
            p.Offset.ShouldBe(k.Offset + 8);
            k.Array!.Length.ShouldBe((i == 0 ? 1 : i < 7 ? 6 : 7) * 1016);
            if (offset == 0) { arrays.Add(k.Array).ShouldBeTrue(); }
            else { k.Array.ShouldBeSameAs(previous); }
            previous = k.Array;
            saved.Add((key, payload));
        }
        await cursor.DisposeAsync();

        batches.ShouldBe([1, 34, 35, 35, 35]);
        arrays.Count.ShouldBe(21);
        saved.Count.ShouldBe(140);
        for (int i = 0; i < saved.Count; i++)
        {
            int value = reverse ? 139 - i : i;
            saved[i].Key.ShouldBe(IndexKey.FromInt64(value));
            saved[i].Payload.Span.SequenceEqual(Payload(value, 1008)).ShouldBeTrue();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Cursor: a split, erase or release at a whole-leaf boundary preserves position")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveNextAsync_LastLeafChanges_ShouldResumeByIdentity(bool reverse)
    {
        foreach (string edit in new[] { "split", "erase", "free", "rollback" })
        {
            await using var harness = new IndexTestHarness();
            var tree = await LoadAsync(harness, 60, 3974);
            await using var cursor = tree.OpenCursor(BTreePayloadTests.Snapshot(), IndexKeyRange.All, reverse);
            for (int i = 0; i < 20; i++) { (await cursor.MoveNextAsync()).ShouldBeTrue(); }
            int first = reverse ? 40 : 18;
            cursor.CurrentEntryReference.ShouldBe(reverse ? 40UL : 19UL);
            cursor.Continuation!.Value.EntryReference.ShouldBe(cursor.CurrentEntryReference);
            var before = BTreeShape.Read(harness.Storage, tree.RootPageId);
            using (var bracket = harness.Storage.BeginTransaction())
            {
                if (edit is "split" or "rollback")
                {
                    // A new, invisible version between the two entries on that leaf.
                    await tree.InsertVersionAsync(bracket, IndexKey.FromInt64(first), (ulong)first, new(20000),
                        default, Payload(first, 3974));
                    BTreeShape.Read(harness.Storage, tree.RootPageId).PageCount.ShouldBe(before.PageCount + 1);
                }
                else
                {
                    for (int i = first; i < first + 2; i++)
                    { await tree.EraseAsync(bracket, IndexKey.FromInt64(i), (ulong)i, default); }
                }
                if (edit == "rollback") { bracket.Rollback(); }
                else { bracket.Commit(); }
            }
            if (edit == "free") { await harness.IndexManager.PruneAsync(new(1)); }
            int delta = edit == "free" ? -1 : edit == "split" ? 1 : 0;
            BTreeShape.Read(harness.Storage, tree.RootPageId).PageCount.ShouldBe(before.PageCount + delta);
            for (int i = 20; i < 60; i++)
            {
                (await cursor.MoveNextAsync()).ShouldBeTrue(edit);
                cursor.CurrentEntryReference.ShouldBe((ulong)(reverse ? 59 - i : i), edit);
            }
            (await cursor.MoveNextAsync()).ShouldBeFalse();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Cursor: a dead run yields after the leaf reaching 256 and observes cancellation")]
    public async Task MoveNextAsync_WideDeadRun_ShouldYieldBetweenLeaves()
    {
        // The first two batches end after 35 rows. A dead leaf has seven rows,
        // so the first wholly invisible batch yields after 37 more leaves.
        await using var harness = new IndexTestHarness();
        var tree = await LoadAsync(harness, 700, 1008, live: 35);
        using var source = new CancellationTokenSource();
        await using var cursor = tree.OpenCursor(BTreePayloadTests.Snapshot(), IndexKeyRange.All,
            cancellationToken: source.Token);
        int batches = 0;
        cursor.BatchRead = () =>
        {
            if (++batches == 3)
            {
                cursor.Count.ShouldBe(0);
                cursor.EntriesExamined.ShouldBe(35 + 37 * 7);
                cursor.Continuation!.Value.Key.Length.ShouldBe(8);
                source.Cancel();
            }
        };
        for (int i = 0; i < 35; i++) { (await cursor.MoveNextAsync()).ShouldBeTrue(); }
        await Should.ThrowAsync<OperationCanceledException>(async () => await cursor.MoveNextAsync());
        batches.ShouldBe(3);
        cursor.Entries.ShouldBeEmpty();
    }

    private static async Task<BTreeIndex> LoadAsync(IndexTestHarness harness, int count, int size, int live = int.MaxValue)
    {
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new IndexDefinition("batches"));
        var bracket = harness.GetStorageTransaction(writer);
        for (int i = 0; i < count; i++)
        {
            await tree.InsertVersionAsync(bracket, IndexKey.FromInt64(i), (ulong)i, default,
                i < live ? default : new(1), Payload(i, size));
        }
        await harness.CommitAsync(writer);
        return tree;
    }

    private static byte[] Payload(int i, int size)
    {
        byte[] bytes = new byte[size];
        new Random(i).NextBytes(bytes);
        return bytes;
    }
}
