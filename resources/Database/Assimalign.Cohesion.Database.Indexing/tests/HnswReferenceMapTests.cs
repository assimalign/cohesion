using System.Buffers.Binary;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswReferenceMapTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: recycled reference mappings survive rotations, rollback and undo of a replacement")]
    public async Task UndoAsync_ReferenceMapAfterReclaim_ShouldRestoreEachLatestVersion()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(30);
        using (var initial = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(initial, writer, 1000, HnswTestModel.Point(1));
            await index.DeleteAsync(initial, writer, 1000);
            initial.Commit();
        }
        (await harness.IndexManager.PruneAsync(new(31), CancellationToken.None)).ShouldBe(1);

        const int count = 127;
        var receipts = new HnswUndo[count];
        writer = PostingTestModel.View(40);
        using (var bracket = harness.Storage.BeginTransaction())
        {
            for (int i = 0; i < count; i++)
            {
                // Multiplication by 53 permutes these keys, including zero.
                int key = 53 * i % count;
                receipts[key] = await index.InsertAsync(bracket, writer, (ulong)key, HnswTestModel.Point(i));
            }
            bracket.Commit();
        }
        var expected = receipts.Select(receipt => receipt.Element).ToArray();
        using (var metadata = harness.Storage.PageManager.GetPage(index.Registration.RootPageId))
        {
            long root = BinaryPrimitives.ReadInt64LittleEndian(metadata.Page.AsBodySpan()[16..]);
            using var dictionary = harness.Storage.PageManager.GetPage(root);
            var node = new BTreeNode(dictionary.Page.AsBodySpan());
            node.IsLeaf.ShouldBeTrue();
            node.EntryCount.ShouldBe((ushort)1);
        }

        // Repoint one existing key to a new physical incarnation, then undo back to its predecessor.
        const int replaced = 37;
        using (var bracket = harness.Storage.BeginTransaction())
        {
            var deleted = await index.DeleteAsync(bracket, writer, replaced);
            var inserted = await index.InsertAsync(bracket, writer, replaced, HnswTestModel.Point(1000));
            index.Pages.ReadLatest(replaced).ShouldBe(inserted.Element);
            await index.UndoAsync(bracket, inserted);
            await index.UndoAsync(bracket, deleted);
            bracket.Commit();
        }
        CheckMappings();

        // Removing all shapes of node changes parent links and can change the persisted root.
        // Rolling back the physical bracket must recover the original complete lookup tree.
        for (int pass = 0; pass < 2; pass++)
        {
            using var erase = harness.Storage.BeginTransaction();
            for (int i = 0; i < count; i++)
            {
                int key = 43 * i % count;
                await index.UndoAsync(erase, receipts[key]);
                expected[key] = 0;
                CheckMappings();
            }
            if (pass == 0)
            {
                erase.Rollback();
                expected = receipts.Select(receipt => receipt.Element).ToArray();
                CheckMappings();
            }
            else { erase.Commit(); }
        }
        CheckMappings();

        void CheckMappings()
        {
            for (int key = 0; key < count; key++)
            {
                index.Pages.ReadLatest((ulong)key).ShouldBe(expected[key]);
            }
        }
    }
}
