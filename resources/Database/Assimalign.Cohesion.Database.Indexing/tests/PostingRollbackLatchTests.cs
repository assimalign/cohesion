using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(BTreeRollbackRaceCollection.Name)]
public sealed class PostingRollbackLatchTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Rollback: only the unlatched posting-page mutant exposes a restored child behind the live pointer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rollback_ReaderHoldingTransitionPointer_ShouldProtectPostingPageUnlessMutated(bool mutant)
    {
        // Arrange: one committed inline posting. A second 520-byte posting exceeds
        // the dictionary's inline budget without growing the small document ledger.
        await using var harness = new IndexTestHarness();
        var (manager, index) = await PostingTestModel.CreateAsync(harness);
        var term = PostingTestModel.Term(3, new byte[PostingIndex.MaxPayloadLength]);
        var seed = await harness.BeginAsync();
        await index.InsertAsync(seed, 1, 8, [term]);
        await harness.CommitAsync(seed);
        var before = harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner);
        index.SkipPostingPageLatchForTest = mutant;
        using var change = harness.Storage.BeginTransaction();
        await index.InsertAsync(change, PostingTestModel.View(20), 2, 9, [term]);
        var child = harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner).Except(before)
            .Single(page => Body(harness, page).AsSpan().StartsWith("PGST"u8));

        // Act: keep the reader's already-resolved child id inside the read latch while
        // rollback runs on its own thread. A restored child is observable only in the mutant.
        long root = manager.ExportRegistrations().Single().RootPageId;
        bool changed = ObserveWhileReading(harness, index, change, root, term.Term, child, mutant, out var rollback);
        await rollback.WaitAsync(TimeSpan.FromSeconds(10));
        index.SkipPostingPageLatchForTest = false;

        // Assert
        changed.ShouldBe(mutant);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), term.Term)).ShouldBe(new ulong[] { 1 });
        index.GetCounters(term.Term).EntryCount.ShouldBe(1L);
        index.GetCounters(term.Term).PostingCount.ShouldBe(1L);
    }

    private static bool ObserveWhileReading(IndexTestHarness harness, PostingIndex index,
        StorageTransaction change, long root, IndexKey key, PageId child, bool mutant, out Task rollback)
    {
        index.Latch.EnterRead();
        try
        {
            long dictionary = BinaryPrimitives.ReadInt64LittleEndian(Body(harness, root).AsSpan(8));
            ChildPointer(harness, dictionary, key).ShouldBe(child.Value);
            byte[] bytes = Body(harness, child);
            using var started = new ManualResetEventSlim();
            rollback = DedicatedTestTask.Run(() => { started.Set(); change.Rollback(); });
            started.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
            bool restored = SpinWait.SpinUntil(() => !Body(harness, child).AsSpan().SequenceEqual(bytes),
                TimeSpan.FromMilliseconds(mutant ? 5000 : 500));
            ChildPointer(harness, dictionary, key).ShouldBe(child.Value);
            return restored;
        }
        finally { index.Latch.ExitRead(); }
    }

    private static long ChildPointer(IndexTestHarness harness, long dictionary, IndexKey key)
    {
        using var handle = harness.Storage.PageManager.GetPage(dictionary);
        var node = new BTreeNode(handle.Page.AsBodySpan());
        node.IsLeaf.ShouldBeTrue();
        for (int i = 0; i < node.EntryCount; i++)
        {
            if (node.GetKey(i).SequenceEqual(key.Encoded.Span))
            {
                var state = node.GetPayload(i);
                state[5].ShouldBe((byte)1);
                return BinaryPrimitives.ReadInt64LittleEndian(state[16..]);
            }
        }
        throw new InvalidOperationException();
    }

    private static byte[] Body(IndexTestHarness harness, PageId page)
    {
        using var handle = harness.Storage.PageManager.GetPage(page);
        return handle.Page.AsBodySpan().ToArray();
    }
}
