using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PostingSplitConflictTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting split: a parent page conflict preserves the old child before and after rollback (#1835)")]
    public async Task InsertAsync_ParentPageWriteConflict_ShouldPreserveCommittedReferencesBeforeAndAfterRollback()
    {
        // Arrange: each 520-byte payload takes 524 bytes encoded. The sixteenth insert
        // splits into two leaves of eight. Seven more inserts fill the right leaf again.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var term = PostingTestModel.Term(1, new byte[PostingIndex.MaxPayloadLength]);
        using (var seed = harness.Storage.BeginTransaction())
        {
            for (ulong reference = 0; reference < 23; reference++)
            { await index.InsertAsync(seed, PostingTestModel.View(10), reference, 3, [term]); }
            seed.Commit();
        }
        var parent = harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner).Single(page =>
        {
            using var pin = harness.Storage.PageManager.GetPage(page);
            var body = pin.Page.AsBodySpan();
            return body.StartsWith("PGST"u8) && body[5] == 1;
        });
        using (var pin = harness.Storage.PageManager.GetPage(parent))
        {
            var body = pin.Page.AsBodySpan();
            BinaryPrimitives.ReadUInt16LittleEndian(body[6..]).ShouldBe((ushort)2);
            long right = BinaryPrimitives.ReadInt64LittleEndian(body[72..]);
            using var leaf = harness.Storage.PageManager.GetPage(right);
            BinaryPrimitives.ReadUInt16LittleEndian(leaf.Page.AsBodySpan()[6..]).ShouldBe((ushort)15);
        }
        var snapshot = PostingTestModel.View(owner: 20, next: 30);
        using var blocker = harness.Storage.BeginTransaction();
        using (harness.Storage.OpenPageForWrite(blocker, parent)) { }
        using var change = harness.Storage.BeginTransaction();

        // Act: a real page lock refuses publication before the split narrows its existing leaf.
        await Should.ThrowAsync<StorageTransactionException>(async () =>
            await index.InsertAsync(change, PostingTestModel.View(30), 23, 3, [term]));
        (await PostingTestModel.ReferencesAsync(index, snapshot, term.Term, 22)).ShouldBe([22UL]);
        change.Rollback();

        // Assert: both the old child contents and the document counters are restored.
        (await PostingTestModel.ReferencesAsync(index, snapshot, term.Term))
            .ShouldBe(Enumerable.Range(0, 23).Select(reference => (ulong)reference));
        index.GetCounters(term.Term).ShouldBe(new PostingCounters(23, 23, 69));
        blocker.Rollback();
    }
}
