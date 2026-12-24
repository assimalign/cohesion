using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using static Assimalign.Cohesion.Database.Indexing.Tests.BTreePruneQueueTests;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class BTreePruneModelTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Queue and sweep preserve snapshots across random writes and crashes")]
    [InlineData(1543)]
    [InlineData(2312)]
    [InlineData(2143)]
    public async Task Pruning_RandomHistory_ShouldPreserveEverySnapshot(int seed)
    {
        // Arrange
        var random = new Random(seed);
        var data = new CrashSimulationStream(true, null, "data");
        var journal = new CrashSimulationStream(false, null, "journal");
        var live = new List<(int Key, ulong Reference)>();
        var readers = new List<(TransactionContext Context, BTreeCursor Cursor, Queue<ulong> Expected)>();
        ulong next = 1;
        ulong reference = 1;
        TransactionSequence Bound() => new(readers.Count == 0 ? next : readers.Min(r => r.Context.Sequence.Value));
        await using var harness = new IndexTestHarness(data, journal, pruneBound: Bound, queue: true);
        var index = await CreateAsync(harness, 0);

        // Act
        for (int step = 0; step < 240; step++)
        {
            int op = random.Next(100);
            if (op < 32 || live.Count == 0)
            {
                var writer = await harness.BeginAsync();
                next = writer.Sequence.Value + 1;
                var added = new List<(int Key, ulong Reference)>();
                int count = random.Next(1, 23);
                for (int i = 0; i < count; i++)
                {
                    int key = random.Next(100);
                    await index.InsertAsync(writer, Key(key), reference);
                    added.Add((key, reference++));
                }
                switch (random.Next(10))
                {
                    case 0:
                        await harness.RollbackAsync(writer);
                        break;
                    case 1:
                        await harness.LogicalRollbackAsync(writer, bracket =>
                        {
                            index.PurgeWriters(bracket, new HashSet<TransactionSequence> { writer.Sequence }).ShouldBe(count);
                            return Task.CompletedTask;
                        });
                        break;
                    default:
                        await harness.CommitAsync(writer);
                        live.AddRange(added);
                        break;
                }
            }
            else if (op < 62)
            {
                var writer = await harness.BeginAsync();
                next = writer.Sequence.Value + 1;
                int low = random.Next(90);
                var victims = live.Where(v => v.Key >= low && v.Key < low + 21).ToHashSet();
                foreach (var (key, id) in victims) { await index.DeleteAsync(writer, Key(key), id); }
                if (random.Next(8) == 0) { await harness.RollbackAsync(writer); }
                else
                {
                    await harness.CommitAsync(writer);
                    live.RemoveAll(victims.Contains);
                }
            }
            else if (op < 72) { harness.Queue!.Run(); }
            else if (op < 80) { await harness.IndexManager.PruneAsync(Bound()); }
            else if (op < 88 && readers.Count < 4)
            {
                var reader = await harness.Manager.BeginAsync();
                next = reader.Sequence.Value + 1;
                bool reverse = random.Next(2) == 0;
                var cursor = index.OpenCursor(reader.Snapshot, IndexKeyRange.All, reverse);
                cursor.BatchSizeOverride = random.Next(1, 6);
                var expected = live.Order().Select(v => v.Reference);
                readers.Add((reader, cursor, new Queue<ulong>(reverse ? expected.Reverse() : expected)));
            }
            else if (readers.Count > 0) { await ReadAsync(random.Next(readers.Count), random.Next(1, 25)); }
            if (step % 20 == 19)
            {
                Shape(harness, index);
                await VerifyAsync(index, live.Order().Select(v => v.Reference));
            }
            if (step % 80 == 79)
            {
                await using var recovered = IndexTestHarness.Reopen(data.CaptureDurable(), journal.CaptureDurable(),
                    harness.IndexManager.ExportRegistrations());
                recovered.IndexManager.TryGetIndex(1, "tree", out var tree).ShouldBeTrue();
                Shape(recovered, tree!);
                await VerifyAsync(tree!, live.Order().Select(v => v.Reference));
                harness.Storage.Checkpoint();
            }
        }

        // Assert
        while (readers.Count > 0) { await ReadAsync(0, int.MaxValue); }
        var last = await harness.BeginAsync();
        next = last.Sequence.Value + 1;
        foreach (var (key, id) in live) { await index.DeleteAsync(last, Key(key), id); }
        await harness.CommitAsync(last);
        for (int pass = 0; pass < 10 && harness.Queue!.HasWork; pass++) { harness.Queue.Run(); }
        Shape(harness, index).LeafCounts.ShouldBe([0]);

        async Task ReadAsync(int position, int count)
        {
            var (reader, cursor, expected) = readers[position];
            while (count-- > 0)
            {
                if (!await cursor.MoveNextAsync())
                {
                    expected.ShouldBeEmpty();
                    await cursor.DisposeAsync();
                    await harness.Manager.CommitAsync(reader);
                    readers.RemoveAt(position);
                    return;
                }
                cursor.CurrentEntryReference.ShouldBe(expected.Dequeue());
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A power loss at each unlink write preserves entries and page ownership")]
    public async Task Unlink_PowerLossAtEachWrite_ShouldKeepEntriesAndAccountForEveryPage()
    {
        for (int crash = 1; ; crash++)
        {
            // Arrange
            var point = new CrashPoint();
            var data = new CrashSimulationStream(true, point, "data");
            var journal = new CrashSimulationStream(false, point, "journal");
            var harness = new IndexTestHarness(data, journal, pruneBound: () => new(ulong.MaxValue), queue: true);
            var index = await CreateAsync(harness, 24);
            var before = Shape(harness, index);
            int count = before.LeafCounts[0];
            await DeleteAsync(harness, index, Enumerable.Range(0, count));
            harness.Storage.Checkpoint();
            var registrations = harness.IndexManager.ExportRegistrations();
            point.CrashAtWrite = point.Writes + crash;
            point.DurableSectors = crash % 17;

            // Act
            try
            {
                harness.Queue!.Run();
                Shape(harness, index).PageCount.ShouldBe(before.PageCount - 1);
                harness.Storage.PageManager.FlushAll();
                harness.Storage.Checkpoint();
            }
            catch (Exception) when (point.HasCrashed) { }
            try { await harness.DisposeAsync(); }
            catch (Exception) when (point.HasCrashed) { }
            await using var recovered = IndexTestHarness.Reopen(data.CaptureDurable(), journal.CaptureDurable(), registrations);

            // Assert
            recovered.IndexManager.TryGetIndex(1, "tree", out var tree).ShouldBeTrue();
            Shape(recovered, tree!).PageCount.ShouldBeOneOf(before.PageCount, before.PageCount - 1);
            await VerifyAsync(tree!, Enumerable.Range(count + 1, 24 - count).Select(i => (ulong)i));
            if (!point.HasCrashed)
            {
                crash.ShouldBeGreaterThan(1);
                break;
            }
        }
    }

    private static async Task VerifyAsync(BTreeIndex tree, IEnumerable<ulong> expected)
    {
        var snapshot = new TransactionSnapshot(new(10000), default, new(10000), []);
        await using var cursor = tree.OpenCursor(snapshot, IndexKeyRange.All);
        var actual = new List<ulong>();
        while (await cursor.MoveNextAsync()) { actual.Add(cursor.CurrentEntryReference); }
        actual.ShouldBe(expected);
    }
}
