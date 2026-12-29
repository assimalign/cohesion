using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class BTreeRowTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Rows: two largest entries fit and one extra byte fails before a write")]
    [InlineData(1, 3981)]
    [InlineData(8, 3974)]
    [InlineData(1024, 2958)]
    public async Task InsertAsync_MaximumPayload_ShouldDependOnKeyLength(int keyLength, int limit)
    {
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("limit"));
        var key = new IndexKey(new byte[keyLength]);
        var payload = new byte[limit];
        new Random(keyLength).NextBytes(payload);
        BTreeIndex.MaxPayloadLength(keyLength).ShouldBe(limit);
        await tree.InsertVersionAsync(harness.GetStorageTransaction(setup), key, 1, default, default, payload);
        await tree.InsertAsync(setup, key, 2, payload);
        await harness.CommitAsync(setup);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.ShouldBe([2]);
        harness.Storage.Checkpoint();

        var writer = await harness.BeginAsync();
        var change = harness.GetStorageTransaction(writer);
        long journal = harness.Storage.JournalLength;
        var large = new byte[limit + 1];
        string message = $"Index payload of {limit + 1} bytes exceeds the {limit}-byte maximum.";
        (await Should.ThrowAsync<IndexException>(async () =>
            await tree.InsertAsync(writer, key, 3, large))).Message.ShouldBe(message);
        (await Should.ThrowAsync<IndexException>(async () =>
            await tree.InsertVersionAsync(change, key, 3, default, default, large))).Message.ShouldBe(message);
        (await Should.ThrowAsync<IndexException>(async () =>
            await tree.ReplacePayloadAsync(change, key, 1, large))).Message.ShouldBe(message);
        harness.Storage.JournalLength.ShouldBe(journal);
        await harness.RollbackAsync(writer);
        await using var cursor = tree.OpenCursor(BTreePayloadTests.Snapshot(), IndexKeyRange.All);
        for (ulong i = 1; i <= 2; i++)
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(i);
            cursor.CurrentPayload.Span.SequenceEqual(payload).ShouldBeTrue();
        }
        (await cursor.MoveNextAsync()).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Rows: ordered leaves fill to capacity for distinct keys and duplicate runs")]
    [InlineData(3974, 2)]
    [InlineData(2400, 3)]
    [InlineData(1008, 7)]
    public async Task InsertVersionAsync_AppendingRows_ShouldFillAllButLast(int size, int capacity)
    {
        foreach (bool duplicate in new[] { false, true })
        {
            await using var harness = new IndexTestHarness();
            var setup = await harness.BeginAsync();
            var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ordered"));
            var payload = new byte[size];
            for (int i = 0; i <= capacity * 50; i++)
            {
                await tree.InsertVersionAsync(harness.GetStorageTransaction(setup),
                    IndexKey.FromInt64(duplicate ? 0 : i), (ulong)i, default, default, payload);
            }
            await harness.CommitAsync(setup);
            BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.ShouldBe(Enumerable.Repeat(capacity, 50).Append(1));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Rows: a single large tombstone queues, prunes and makes room for a whole row")]
    public async Task DeleteAsync_OneLargeTombstone_ShouldReportAndRecoverItsSpace()
    {
        ulong bound = 1;
        await using var harness = new IndexTestHarness(pruneBound: () => new(bound), queue: true);
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new IndexDefinition("prune"));
        var payload = new byte[BTreeIndex.MaxPayloadLength(8)];
        for (int i = 0; i < 2; i++) { await tree.InsertAsync(writer, IndexKey.FromInt64(i), (ulong)i, payload); }
        await harness.CommitAsync(writer);
        var delete = await harness.BeginAsync();
        await tree.DeleteAsync(delete, IndexKey.FromInt64(1), 1);
        await harness.CommitAsync(delete);
        harness.Queue!.Count.ShouldBe(1);
        harness.Queue.Run().ShouldBe(0);
        bound = delete.Sequence.Value + 1;
        harness.Queue.Run().ShouldBe(1);
        using (var handle = harness.Storage.PageManager.GetPage(tree.RootPageId))
        {
            new BTreeNode(handle.Page.AsBodySpan()).OrphanedLeafBytes.ShouldBe(4010);
        }

        // First reclaim a removed entry, then prune a full leaf during insertion.
        var second = await harness.BeginAsync();
        await tree.InsertAsync(second, IndexKey.FromInt64(2), 2, payload);
        await tree.DeleteAsync(second, IndexKey.FromInt64(0), 0);
        await harness.CommitAsync(second);
        bound = second.Sequence.Value + 1;
        var third = await harness.BeginAsync();
        await tree.InsertAsync(third, IndexKey.FromInt64(3), 3, payload);
        await harness.CommitAsync(third);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.ShouldBe([2]);
        using var page = harness.Storage.PageManager.GetPage(tree.RootPageId);
        var leaf = new BTreeNode(page.Page.AsBodySpan());
        leaf.OrphanedLeafBytes.ShouldBe(0);
        leaf.GetEntryReference(0).ShouldBe(2UL);
        leaf.GetEntryReference(1).ShouldBe(3UL);
    }

    private sealed record Row(IndexKey Key, ulong Reference, ulong Writer, ulong Deleter, byte[] Payload);

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Rows: mixed edits and pruning match a sorted snapshot model in both directions")]
    [InlineData(2312)]
    [InlineData(1542)]
    public async Task OpenCursor_MixedRows_ShouldMatchModel(int seed)
    {
        var random = new Random(seed);
        var rows = new List<Row>();
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("model"));
        await harness.CommitAsync(setup);
        for (int step = 1; step <= 600; step++)
        {
            var transaction = await harness.BeginAsync();
            var bracket = harness.GetStorageTransaction(transaction);
            ulong sequence = transaction.Sequence.Value;
            ulong horizon = sequence > 50 ? sequence - 50 : 1;
            int op = random.Next(10);
            int index = random.Next(rows.Count);
            var selected = rows.Count > 0 ? rows[index] : null;
            if (op < 4 || selected is null)
            {
                var key = IndexKey.FromInt64(random.Next(24));
                var row = new Row(key, (ulong)step, op < 2 ? 0 : sequence, 0, Payload());
                await tree.InsertVersionAsync(bracket, key, row.Reference, new(row.Writer), default, row.Payload);
                rows.Add(row);
            }
            else if (op == 4)
            {
                await tree.EraseAsync(bracket, selected.Key, selected.Reference, new(new(selected.Writer), 0));
                rows.RemoveAt(index);
            }
            else if (op < 7 && selected.Deleter == 0)
            {
                await tree.DeleteAsync(transaction, selected.Key, selected.Reference);
                rows[index] = selected with { Deleter = sequence };
            }
            else if (selected.Writer == 0 && selected.Deleter == 0)
            {
                byte[] bytes = Payload();
                (await tree.ReplacePayloadAsync(bracket, selected.Key, selected.Reference, bytes)).ShouldBeTrue();
                rows[index] = selected with { Payload = bytes };
            }
            await harness.CommitAsync(transaction);
            if (step % 17 == 0)
            {
                await harness.IndexManager.PruneAsync(new(horizon));
                rows.RemoveAll(r => r.Deleter != 0 && r.Deleter < horizon);
            }
            if (step % 5 != 0) { continue; }

            string trace = $"seed {seed}, step {step}";
            foreach (ulong maximum in new[] { sequence + 1, horizon + (sequence - horizon) / 2 })
            {
                var snapshot = new TransactionSnapshot(new(ulong.MaxValue), new(horizon), new(maximum), [new(horizon)]);
                bool Visible(ulong stamp) => stamp < maximum && stamp != horizon;
                var expected = rows.Where(r => Visible(r.Writer) && (r.Deleter == 0 || !Visible(r.Deleter)))
                    .OrderBy(r => r.Key).ThenBy(r => r.Reference).ToArray();
                foreach (bool reverse in new[] { false, true })
                {
                    await using var cursor = tree.OpenCursor(snapshot, IndexKeyRange.All, reverse);
                    if (reverse) { Array.Reverse(expected); }
                    foreach (var row in expected)
                    {
                        (await cursor.MoveNextAsync()).ShouldBeTrue(trace);
                        cursor.CurrentKey.ShouldBe(row.Key, trace);
                        cursor.CurrentEntryReference.ShouldBe(row.Reference, trace);
                        cursor.CurrentPayload.Span.SequenceEqual(row.Payload).ShouldBeTrue(trace);
                    }
                    (await cursor.MoveNextAsync()).ShouldBeFalse(trace);
                }
            }
        }
        BTreeShape.Read(harness.Storage, tree.RootPageId).Height.ShouldBeGreaterThan(1);

        byte[] Payload()
        {
            int max = BTreeIndex.MaxPayloadLength(8);
            byte[] bytes = new byte[random.Next(6) switch { 0 => 0, 1 => max, _ => random.Next(max + 1) }];
            random.NextBytes(bytes);
            return bytes;
        }
    }
}
