using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class BTreeChangeSetModelTests
{
    // A short history per tree keeps all three heights in play for 1,000 sets per index kind.
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Random sets match single calls")]
    [InlineData(false, 1, 12, 20, 20, false)]
    [InlineData(false, 1, 12, 20, 20, true)]
    [InlineData(false, 2, 64, 10, 40, false)]
    [InlineData(false, 2, 64, 10, 40, true)]
    [InlineData(false, 3, 60, 25, 8, false)]
    [InlineData(false, 3, 60, 25, 8, true)]
    [InlineData(true, 1, 12, 20, 20, false)]
    [InlineData(true, 1, 12, 20, 20, true)]
    [InlineData(true, 2, 64, 10, 40, false)]
    [InlineData(true, 2, 64, 10, 40, true)]
    [InlineData(true, 3, 60, 25, 8, false)]
    [InlineData(true, 3, 60, 25, 8, true)]
    public async Task ApplyAsync_RandomVersions_ShouldMatchSingleCallsAfterEverySetAndReopen(
        bool unique, int height, int rows, int trials, int rounds, bool ranged)
    {
        // Both indexes share a writer so every stamp, including a tombstone, must match.
        // Keep dead versions. Repacking can otherwise remove different safe histories.
        var random = new Random(12751 + height);
        var cuts = new Random(3417);
        var changes = new BTreeChangeSet();
        var slots = Enumerable.Range(0, rows).ToArray();
        var keys = slots.Select(i => Key(!unique && i < rows / 2 ? 0 : i, height)).ToArray();
        for (int trial = 0; trial < trials; trial++)
        {
            using var data = new MemoryStream();
            using var journal = new MemoryStream();
            await using var harness = new IndexTestHarness(new SimulatedDurableFileHandle(data),
                new SimulatedDurableFileHandle(journal));
            var setup = await harness.BeginAsync();
            var singles = await harness.IndexManager.CreateIndexAsync(setup, 1,
                new("singles", IsUnique: unique));
            var batch = await harness.IndexManager.CreateIndexAsync(setup, 2,
                new("batch", IsUnique: unique));
            var live = new bool[rows];
            for (int i = 0; i < rows; i++)
            {
                await singles.InsertAsync(setup, keys[i], (ulong)i, (uint)i, default);
                await batch.InsertAsync(setup, keys[i], (ulong)i, (uint)i, default);
                live[i] = true;
            }
            await harness.CommitAsync(setup);

            for (int round = 0; round < rounds; round++)
            {
                // Replace, retire and re-create mappings in any input order. A second
                // delete must miss even if a replacement was supplied before it.
                var next = (bool[])live.Clone();
                var input = new List<Change>();
                random.Shuffle(slots);
                foreach (int i in slots.Take(random.Next(1, 7)))
                {
                    input.Add(new(i, 0, null));
                    if (random.Next(4) == 0) { input.Add(new(i, 0, null)); }
                    next[i] = !live[i] || random.Next(4) != 0;
                    if (next[i])
                    {
                        var payload = new byte[random.Next(17)];
                        random.NextBytes(payload);
                        input.Add(new(i, (uint)random.Next(8), payload));
                    }
                }
                var shuffled = input.ToArray();
                random.Shuffle(shuffled);
                changes.Clear();
                var writer = await harness.BeginAsync();
                var expected = new BTreeEntryVersion?[shuffled.Length];
                for (int n = 0; n < shuffled.Length; n++)
                {
                    var (i, step, payload) = shuffled[n];
                    if (payload is null)
                    {
                        changes.AddDelete(keys[i].Encoded.Span, (ulong)i).ShouldBe(n);
                        expected[n] = await singles.DeleteAsync(writer, keys[i], (ulong)i);
                    }
                    else
                    {
                        changes.AddInsert(keys[i].Encoded.Span, (ulong)i, step, payload)
                            .ShouldBe(n);
                    }
                }
                foreach (var (i, step, payload) in shuffled)
                {
                    if (payload is not null)
                    {
                        await singles.InsertAsync(writer, keys[i], (ulong)i, step, payload);
                    }
                }

                int position = 0;
                do
                {
                    int count = ranged ? cuts.Next(1, 5) : int.MaxValue;
                    position = await batch.ApplyAsync(writer, changes, position, count);
                }
                while (position < changes.Count);

                for (int n = 0; n < shuffled.Length; n++)
                {
                    var (i, _, payload) = shuffled[n];
                    changes.GetKey(n).ShouldBe(keys[i]);
                    changes.GetEntryReference(n).ShouldBe((ulong)i);
                    if (payload is null) { changes.GetDeletedVersion(n).ShouldBe(expected[n]); }
                }
                await VerifyAsync(harness, singles, batch, height);
                if (random.Next(5) == 0)
                {
                    await harness.RollbackAsync(writer);
                    await VerifyAsync(harness, singles, batch, height);
                }
                else
                {
                    await harness.CommitAsync(writer);
                    live = next;
                }
            }

            await using var reopened = IndexTestHarness.Reopen(data.ToArray(), journal.ToArray(),
                harness.IndexManager.ExportRegistrations());
            reopened.IndexManager.TryGetIndex(1, "singles", out var reference).ShouldBeTrue();
            reopened.IndexManager.TryGetIndex(2, "batch", out var recovered).ShouldBeTrue();
            await VerifyAsync(reopened, reference, recovered, height);
            await CompareAsync(batch, recovered);
        }
    }

    private static IndexKey Key(int value, int height)
    {
        // Empty, short and prefix keys, then two widths with equal first eight bytes.
        int length = height switch { 1 => value % 10, 2 => 100, _ => BTreeIndex.MaxKeyLength };
        if (height == 1 && value >= 10) { return new(new byte[] { 0, (byte)value }); }
        var bytes = new byte[length];
        if (length != 0) { bytes[^1] = (byte)(value * 23); }
        return new(bytes);
    }

    private static async Task VerifyAsync(IndexTestHarness harness, BTreeIndex singles,
        BTreeIndex batch, int height)
    {
        var shape = BTreeShape.Read(harness.Storage, batch.RootPageId);
        shape.Height.ShouldBe(height);
        shape.PageCount.ShouldBe(harness.Storage.GetOwnerIndexPageCount(2));
        CheckOrder(harness, batch.RootPageId, BTreeSearchKey.AtKey(default), default, false);
        await CompareAsync(singles, batch);
    }

    private static async Task CompareAsync(BTreeIndex expected, BTreeIndex actual)
    {
        await using var left = expected.OpenVersionCursor(IndexKeyRange.All);
        await using var right = actual.OpenVersionCursor(IndexKeyRange.All);
        while (await left.MoveNextAsync())
        {
            (await right.MoveNextAsync()).ShouldBeTrue();
            right.CurrentKey.ShouldBe(left.CurrentKey);
            right.CurrentEntryReference.ShouldBe(left.CurrentEntryReference);
            right.CurrentVersion.ShouldBe(left.CurrentVersion);
            right.CurrentDeleter.ShouldBe(left.CurrentDeleter);
            right.CurrentPayload.Span.SequenceEqual(left.CurrentPayload.Span).ShouldBeTrue();
        }
        (await right.MoveNextAsync()).ShouldBeFalse();
    }

    // BTreeShape checks balanced depth, page uniqueness and both sibling links. Also
    // prove that every separator is ordered and every leaf stays inside all its fences.
    private static void CheckOrder(IndexTestHarness harness, long id, BTreeSearchKey low,
        BTreeSearchKey high, bool bounded)
    {
        using var handle = harness.Storage.PageManager.GetPage(id);
        var node = new BTreeNode(handle.Page.AsBodySpan());
        if (node.IsLeaf)
        {
            if (node.EntryCount == 0) { return; }
            node.CompareToEntry(low, 0).ShouldBeLessThanOrEqualTo(0);
            for (int i = 1; i < node.EntryCount; i++)
            {
                node.CompareToEntry(node.GetLeafEntry(i - 1).Position, i).ShouldBeLessThan(0);
            }
            if (bounded) { node.CompareToEntry(high, node.EntryCount - 1).ShouldBeGreaterThan(0); }
            return;
        }
        for (int i = 0; i < node.EntryCount; i++)
        {
            var separator = node.GetSeparator(i);
            node.CompareToSeparator(low, i).ShouldBeLessThan(0);
            if (bounded) { node.CompareToSeparator(high, i).ShouldBeGreaterThan(0); }
            CheckOrder(harness, node.GetChildAt(i - 1), low, separator, true);
            low = separator;
        }
        CheckOrder(harness, node.GetChildAt(node.EntryCount - 1), low, high, bounded);
    }

    private readonly record struct Change(int Slot, uint Step, byte[]? Payload);
}
