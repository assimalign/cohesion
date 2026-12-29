using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class BTreeLeafSplitTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Split: the only fitting cut is before the incoming row")]
    public async Task InsertVersionAsync_IncomingIsFirstRight_ShouldUseItsSeparator()
    {
        // The two largest footprints include four reserved bytes each. Format 3
        // stores 4,012 of those 4,016 bytes, leaving the same unique cut.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("cut"));
        int[] sizes = [100, 4012, 4012, 3900];
        var bracket = harness.GetStorageTransaction(setup);
        foreach (int i in new[] { 0, 1, 3, 2 })
        {
            await tree.InsertVersionAsync(bracket, IndexKey.FromInt64(i), (ulong)i, default, default,
                new byte[sizes[i] - 38]);
        }

        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.ShouldBe([2, 2]);
        using (var root = harness.Storage.PageManager.GetPage(tree.RootPageId))
        {
            var node = new BTreeNode(root.Page.AsBodySpan());
            node.GetKey(0).SequenceEqual(IndexKey.FromInt64(2).Encoded.Span).ShouldBeTrue();
        }
        await harness.RollbackAsync(setup);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Split: every insertion and growth slot agrees with a byte oracle")]
    [InlineData(1196)]
    [InlineData(1809)]
    public async Task SplitLeaf_RandomFootprints_ShouldPartitionTheFinalOrder(int seed)
    {
        // Reuse a committed empty root. Rolling each case back also exercises
        // the fixed root's pre-image and reuse of both child page ids.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("random"));
        await harness.CommitAsync(setup);
        var random = new Random(seed);
        int cases = 0;
        for (int sample = 0; sample < 203; sample++)
        {
            // Include the two-row limit and the smallest possible entry,
            // an empty key ordered entirely by its reference.
            int n = sample switch { 200 or 201 => 2, 202 => 60, _ => random.Next(3, 10) };
            int keyLength = sample switch
            {
                200 => BTreeIndex.MaxKeyLength,
                201 or 202 => 0,
                _ => sample % 4 == 0 ? 1 : random.Next(1, Math.Min(1024, 4900 / n) + 1),
            };
            int minimum = keyLength + 28;
            int maximum = minimum + 2 + BTreeIndex.MaxPayloadLength(keyLength);
            int gap = random.Next(minimum + 32, Math.Min(maximum - 1, minimum + 1700));
            int remaining = BTreeNode.LeafCapacity - gap;
            var sizes = new int[n];
            for (int i = 0; i < n; i++)
            {
                int rest = n - i - 1;
                int lo = Math.Max(minimum + 3, remaining - rest * maximum);
                int hi = Math.Min(maximum, remaining - rest * (minimum + 3));
                bool smallest = i == 0 && n > 2 && (sample % 4 == 0 || keyLength == 0);
                sizes[i] = smallest ? minimum : random.Next(lo, hi + 1);
                remaining -= sizes[i];
            }
            var keys = new IndexKey[n + 1];
            for (int i = 0; i <= n; i++)
            {
                byte[] key = new byte[keyLength];
                if (keyLength > 0 && sample % 3 != 0) { key[^1] = (byte)i; }
                keys[i] = new IndexKey(key);
            }

            foreach (bool replace in new[] { false, true })
            {
                foreach (bool orphan in new[] { false, true })
                {
                    for (int at = 0; at <= n; at++)
                    {
                        await ExerciseAsync(at, replace, orphan);
                        cases++;
                    }
                }
            }

            async Task ExerciseAsync(int at, bool replace, bool orphan)
            {
                string trace = $"seed {seed}, sample {sample}, slot {at}, replace {replace}, orphan {orphan}";
                int incoming = sample % 5 == 0 ? maximum : random.Next(gap + 1, maximum + 1);
                int[] final = [.. sizes.Take(at), incoming, .. sizes.Skip(at)];
                var payloads = new byte[n + 1][];
                using var change = harness.Storage.BeginTransaction();
                for (int i = 0; i <= n; i++)
                {
                    var payload = new byte[Math.Max(0, final[i] - minimum - 2)];
                    random.NextBytes(payload);
                    payloads[i] = payload;
                    if (i != at)
                    {
                        await tree.InsertVersionAsync(change, keys[i], (ulong)i, new((ulong)i + 1),
                            new((ulong)i + 10), payload);
                    }
                    else if (replace)
                    {
                        await tree.InsertVersionAsync(change, keys[i], (ulong)i, default, default);
                    }
                }
                if (orphan)
                {
                    // A removed slot leaves its body in the gap. Reserve enough
                    // for it even when the old replacement key is wide.
                    var extra = new IndexKey(new byte[] { 255 });
                    int available = gap - (replace ? minimum : 0);
                    await tree.InsertVersionAsync(change, extra, 99, default, default, new byte[available - 31]);
                    await tree.EraseAsync(change, extra, 99, default);
                }
                if (replace)
                {
                    (await tree.ReplacePayloadAsync(change, keys[at], (ulong)at, payloads[at])).ShouldBeTrue(trace);
                }
                else
                {
                    await tree.InsertVersionAsync(change, keys[at], (ulong)at, default, default, payloads[at]);
                }

                using (var page = harness.Storage.PageManager.GetPage(tree.RootPageId))
                {
                    var root = new BTreeNode(page.Page.AsBodySpan());
                    root.IsLeaf.ShouldBeFalse(trace);
                    root.EntryCount.ShouldBe((ushort)1, trace);
                    var separator = root.GetSeparator(0);
                    long left = root.LeftmostChild, right = root.GetChild(0);
                    int seen = 0;
                    foreach (long id in new[] { left, right })
                    {
                        using var handle = harness.Storage.PageManager.GetPage(id);
                        var node = new BTreeNode(handle.Page.AsBodySpan());
                        node.IsLeaf.ShouldBeTrue(trace);
                        node.PrevLeaf.ShouldBe(id == left ? -1 : left, trace);
                        node.NextLeaf.ShouldBe(id == left ? right : -1, trace);
                        node.EntryCount.ShouldBeGreaterThan((ushort)0, trace);
                        int used = 0;
                        for (int j = 0; j < node.EntryCount; j++, seen++)
                        {
                            (node.CompareToEntry(separator, j) > 0).ShouldBe(id == left, trace);
                            node.GetKey(j).SequenceEqual(keys[seen].Encoded.Span).ShouldBeTrue(trace);
                            node.GetPayload(j).SequenceEqual(payloads[seen]).ShouldBeTrue(trace);
                            node.GetEntryReference(j).ShouldBe((ulong)seen, trace);
                            node.GetWriter(j).ShouldBe(seen == at ? 0UL : (ulong)seen + 1, trace);
                            node.GetDeleter(j).ShouldBe(seen == at ? 0UL : (ulong)seen + 10, trace);
                            used += final[seen];
                        }
                        used.ShouldBeLessThanOrEqualTo(BTreeNode.LeafCapacity, trace);
                        if (id == right) { continue; }
                        if (!replace && at == n) { seen.ShouldBe(n, trace); }
                        else
                        {
                            int total = final.Sum();
                            int best = Enumerable.Range(1, n).Min(k => Math.Abs(2 * final.Take(k).Sum() - total));
                            Math.Abs(2 * used - total).ShouldBe(best, trace);
                        }
                    }
                    seen.ShouldBe(n + 1, trace);
                }
                change.Rollback();
            }
        }
        cases.ShouldBeGreaterThan(5_000);
    }
}
