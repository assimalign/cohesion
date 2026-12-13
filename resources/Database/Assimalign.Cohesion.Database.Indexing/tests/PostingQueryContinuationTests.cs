using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PostingQueryContinuationTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Query budget: required workspace evicts optional leaf continuations and reuses their full charge")]
    public void Reserve_RequiredWorkspaceNeedsCacheBytes_ShouldReleaseAllLeafContinuations()
    {
        // Arrange
        const int existingCharge = 64;
        const int required = 2 * PostingTree.LeafContinuation.WorkspaceBytes + 16;
        var budget = new PostingQueryBudget(1, existingCharge + required);
        budget.Reserve(existingCharge).ShouldBeTrue();
        var first = new PostingQueryTerm(PostingTerm.EncodeKey("first"), 100);
        var second = new PostingQueryTerm(PostingTerm.EncodeKey("second"), 100);
        budget.TryCacheLeaf(first);
        budget.TryCacheLeaf(second);
        first.Continuation.ShouldNotBeNull();
        second.Continuation.ShouldNotBeNull();

        // Act
        bool reserved = budget.Reserve(required);

        // Assert
        reserved.ShouldBeTrue();
        budget.StoppedAtBound.ShouldBeFalse();
        first.Continuation.ShouldBeNull();
        second.Continuation.ShouldBeNull();
        budget.Reserve(1).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - OpenScan: a sequential scan decodes each unchanged slab in bounded batches")]
    [InlineData(false, 1024 * 1024)]
    [InlineData(true, 1024 * 1024)]
    [InlineData(true, 8192)]
    public async Task OpenScan_SequentialPostings_ShouldReturnEveryReferenceWithinBudget(bool bulk, int memoryLimit)
    {
        // Arrange
        const int documents = 4096;
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        var term = PostingTerm.Encode(TextLexeme.Create("needle", [TextPosition.Create(1)]));
        if (bulk)
        {
            index.BulkBuild(writer, Enumerable.Range(0, documents).Select(i => ((ulong)i, 1)),
                Enumerable.Range(0, documents).Select(i => (term.Term, (ulong)i, term.Payload))).Sum().ShouldBe(2 * documents);
        }
        else
        {
            PostingTerm[] terms = [term];
            for (int first = 0; first < documents; first += 64)
            {
                using var bracket = harness.Storage.BeginTransaction();
                for (int i = first; i < first + 64; i++) { await index.InsertAsync(bracket, writer, (ulong)i, 1, terms); }
                bracket.Commit();
            }
        }
        var slabs = new HashSet<long>();
        int batches = 0, examined = 0, prefix = 0;
        index.BatchDecodedForTest = (page, _, decoded, skipped) =>
        {
            slabs.Add(page);
            batches++;
            examined += decoded - skipped;
            prefix += skipped;
        };

        // Act
        await using var scan = index.OpenScan(PostingTestModel.View(20), TextQuery.ParseLiteral("needle"), memoryLimitBytes: memoryLimit);
        var hits = new List<ulong>();
        while (await scan.MoveNextAsync()) { hits.Add(scan.CurrentEntryReference); }

        // Assert
        scan.StoppedAtBound.ShouldBeFalse();
        hits.ShouldBe(Enumerable.Range(0, documents).Select(i => (ulong)i));
        examined.ShouldBe(documents);
        slabs.Count.ShouldBeGreaterThan(1);
        batches.ShouldBeGreaterThan(slabs.Count);
        // A tight budget can use the original logical seek. With room for a continuation,
        // allow a single 32-record warm-up batch per slab before checking linear work.
        if (memoryLimit > 8192) { prefix.ShouldBeLessThanOrEqualTo(32 * slabs.Count); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - OpenScan: an equal-sized prefix rewrite and its physical rollback invalidate a saved offset")]
    public async Task OpenScan_ReattachedWriterRewritesAndRollsBackPrefix_ShouldReturnEveryReferenceOnce()
    {
        // Arrange
        const int documents = 600;
        await using var harness = new IndexTestHarness();
        var (manager, index) = await PostingTestModel.CreateAsync(harness);
        var term = PostingTerm.Encode(TextLexeme.Create("needle", [TextPosition.Create(1)]));
        index.BulkBuild(PostingTestModel.View(10), Enumerable.Range(0, documents).Select(i => (Reference(i), 1)),
            Enumerable.Range(0, documents).Select(i => (term.Term, Reference(i), term.Payload))).Sum().ShouldBe(2 * documents);
        var reattached = PostingIndexManager.Create(BTreeIndexManager.Create(harness.IndexManager.Options), manager.ExportRegistrations());
        reattached.TryGetIndex(PostingTestModel.Owner, PostingTestModel.Name, out var writer).ShouldBeTrue();
        var deleter = PostingTestModel.View(35);
        PostingUndo deletion;
        using (var seed = harness.Storage.BeginTransaction())
        {
            deletion = await writer.DeleteAsync(seed, deleter, Reference(documents - 1), [term]);
            // Advance the undo floor now so moving the older stamp later also preserves
            // the dictionary value, including its floor, count and root page.
            var temporary = await writer.DeleteAsync(seed, deleter, Reference(documents - 2), [term]);
            await writer.UndoAsync(seed, temporary);
            seed.Commit();
        }
        // The snapshot sees the seeded rows and considers both tombstones invisible.
        int prefetched = 0;
        long slab = 0;
        index.BatchDecodedForTest = (page, _, decoded, skipped) => { slab = page; prefetched += decoded - skipped; };
        await using var scan = index.OpenScan(PostingTestModel.View(20, 30), TextQuery.ParseLiteral("needle"));
        var hits = new List<ulong>();
        await ConsumeBatchAsync();
        await ConsumeBatchAsync();
        long initialSlab = slab;
        byte[] original = ReadSlab();

        // Act
        // Moving the stamp from the last record to the first shifts the consumed prefix
        // while preserving the leaf id, record count, used length and maximum reference.
        byte[] rewritten;
        using (var change = harness.Storage.BeginTransaction())
        {
            await writer.UndoAsync(change, deletion);
            await writer.DeleteAsync(change, deleter, 0, [term]);
            rewritten = ReadSlab();
            await ConsumeBatchAsync();
            change.Rollback();
        }
        byte[] restored = ReadSlab();
        while (await scan.MoveNextAsync()) { hits.Add(scan.CurrentEntryReference); }

        // Assert
        slab.ShouldBe(initialSlab);
        rewritten.AsSpan(0, 32).SequenceEqual(original.AsSpan(0, 32)).ShouldBeTrue();
        rewritten.AsSpan(32, 32).SequenceEqual(original.AsSpan(32, 32)).ShouldBeFalse();
        restored.ShouldBe(original);
        scan.StoppedAtBound.ShouldBeFalse();
        hits.ShouldBe(Enumerable.Range(0, documents).Select(Reference));

        static ulong Reference(int i) => 3UL * (ulong)i;

        async Task ConsumeBatchAsync()
        {
            do
            {
                (await scan.MoveNextAsync()).ShouldBeTrue();
                hits.Add(scan.CurrentEntryReference);
            } while (hits.Count < prefetched);
        }

        byte[] ReadSlab()
        {
            using var handle = harness.Storage.PageManager.GetPage((PageId)initialSlab);
            return handle.Page.AsBodySpan().ToArray();
        }
    }
}
