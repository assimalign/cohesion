using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class BTreeEstimateRangeTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Shared range paths match independent descents exactly")]
    [InlineData(0, 1)]
    [InlineData(9, 1)]
    [InlineData(90, 2)]
    [InlineData(420, 3)]
    public async Task EstimateRange_RandomBounds_ShouldMatchSeparatePaths(int count, int height)
    {
        // Arrange: long common prefixes keep the three-level tree small. One key spans leaves.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("estimate"));
        var random = new Random(1535 + count);
        var order = Enumerable.Range(0, count).ToArray();
        random.Shuffle(order);
        foreach (int i in order)
        { await tree.InsertAsync(setup, Key(i % 8 == 0 ? 0 : i * 2), (ulong)i); }
        await harness.CommitAsync(setup);
        BTreeShape.Read(harness.Storage, tree.RootPageId).Height.ShouldBe(height);

        // Act and assert
        for (int i = 0; i < 20_000; i++)
        {
            int a = random.Next(count + 1) * 2;
            int b = random.Next(count + 1) * 2;
            var start = Key(a);
            var missing = Key(a + 1);
            var range = (i % 10) switch
            {
                0 => new IndexKeyRange(start, start, true, true),
                1 => new IndexKeyRange(missing, missing, true, true),
                2 => new IndexKeyRange(Key(a, prefix: true), Key(a + 16, prefix: true)),
                3 => new IndexKeyRange(null, start, true, random.Next(2) == 0),
                4 => new IndexKeyRange(start, null, random.Next(2) == 0),
                5 => new IndexKeyRange(missing, start),
                6 => new IndexKeyRange(start, start, false, false),
                7 => IndexKeyRange.All,
                8 => new IndexKeyRange(start, Key(a + random.Next(1, 30)), false, false),
                _ => new IndexKeyRange(start, Key(b), random.Next(2) == 0, random.Next(2) == 0)
            };
            tree.EstimateRange(range).ShouldBe(SeparatePaths(harness.Storage, tree, range), $"range {i}, keys {a}, {b}");
        }

        static IndexKey Key(int value, bool prefix = false)
        {
            var bytes = new byte[prefix ? 508 : 512];
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(504), value / 16);
            if (!prefix) { BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(508), value); }
            return new(bytes);
        }
    }

    // Independent reference calculation. Keep the two paths separate even on a shared page.
    private const int estimateSamples = 8;

    private static long SeparatePaths(Storage.Storage storage, BTreeIndex tree, IndexKeyRange range)
    {
        var low = range.Start is { } start
            ? range.IsStartInclusive ? BTreeSearchKey.AtKey(start.Encoded.Span) : BTreeSearchKey.AfterKey(start.Encoded.Span)
            : BTreeSearchKey.AtKey(default);
        var high = range.End is { } end
            ? range.IsEndInclusive ? BTreeSearchKey.AfterKey(end.Encoded.Span) : BTreeSearchKey.AtKey(end.Encoded.Span)
            : BTreeSearchKey.AtKey(default);
        Span<long> samples = stackalloc long[estimateSamples];
        Span<long> children = stackalloc long[estimateSamples];
        tree.Latch.EnterRead();
        try
        {
            long first = tree.RootPageId, last = tree.RootPageId;
            double between = 0; // Nodes of the current level strictly between the two paths.
            int sampled = 0;
            while (true)
            {
                using var firstHandle = storage.PageManager.GetPage((PageId)first);
                using var lastHandle = storage.PageManager.GetPage((PageId)last);
                var firstNode = new BTreeNode(firstHandle.Page.AsBodySpan());
                var lastNode = new BTreeNode(lastHandle.Page.AsBodySpan());
                bool leaf = firstNode.IsLeaf;
                int from = Position(firstNode, low, range.Start.HasValue, first: true);
                int to = Position(lastNode, high, range.End.HasValue, first: false);
                if (first == last && (leaf || to < from)) { return Math.Max(0, to - from); }

                // Beside the first path everything after it belongs to the range, beside the last one
                // everything before it.
                int after = first == last ? to - from - 1 : firstNode.EntryCount - from;
                int before = first == last ? 0 : to;
                double total = 0;
                for (int i = 0; i < sampled; i++) { total += Count(samples[i]); }
                double middle = sampled == 0 ? 0 : between * total / sampled;
                double inside = after + middle + before;
                if (leaf) { return (long)Math.Round(inside); }

                int chosen = (int)Math.Clamp(inside, 0, estimateSamples);
                for (int i = 0; i < chosen; i++)
                {
                    double position = (i + 0.5) * inside / chosen;
                    if (position < after) { children[i] = firstNode.GetChildAt(from + (int)position); }
                    else if (position >= after + middle) { children[i] = lastNode.GetChildAt(Math.Min((int)(position - after - middle), to - 1) - 1); }
                    else
                    {
                        double share = (position - after) / middle * sampled;
                        int sample = Math.Min((int)share, sampled - 1);
                        children[i] = Child(samples[sample], share - sample);
                    }
                }
                children.CopyTo(samples);
                sampled = chosen;
                between = inside;
                first = firstNode.GetChildAt(from - 1);
                last = lastNode.GetChildAt(to - 1);
            }
        }
        finally { tree.Latch.ExitRead(); }

        // The ordinal of the child a bound descends into, or of the first entry at or after it on a leaf.
        static int Position(in BTreeNode node, in BTreeSearchKey bound, bool bounded, bool first)
            => node.IsLeaf ? bounded ? node.FindLowerBound(bound) : first ? 0 : node.EntryCount
                : bounded ? node.FindChildSlot(bound) + 1 : first ? 0 : node.EntryCount;

        // The entries of a leaf or the children of an interior node.
        int Count(long page)
        {
            using var handle = storage.PageManager.GetPage((PageId)page);
            var node = new BTreeNode(handle.Page.AsBodySpan());
            return node.EntryCount + (node.IsLeaf ? 0 : 1);
        }

        long Child(long page, double share)
        {
            using var handle = storage.PageManager.GetPage((PageId)page);
            var node = new BTreeNode(handle.Page.AsBodySpan());
            return node.GetChildAt(Math.Min((int)(share * (node.EntryCount + 1)), node.EntryCount) - 1);
        }
    }
}
