using System;
using System.Buffers.Binary;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingTreeTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: malformed term state or inline varbyte reports the actual dictionary leaf")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveNextAsync_DamagedInlineDictionaryValue_ShouldIdentifyItsLeaf(bool damageHeader)
    {
        // Arrange: force the final term onto a dictionary leaf below its root.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var terms = new PostingTerm[24];
        for (int i = 0; i < terms.Length; i++)
        {
            var bytes = new byte[PostingIndex.MaxTermLength];
            bytes[0] = (byte)(i + 1);
            terms[i] = new(new IndexKey(bytes), new byte[] { 2 });
        }
        var writer = await harness.BeginAsync();
        await index.InsertAsync(writer, 3, 5, terms);
        await harness.CommitAsync(writer);
        var term = terms[^1].Term;

        using var damage = harness.Storage.BeginTransaction();
        long leafId = 0;
        index.Latch.EnterWrite();
        try
        {
            foreach (var page in harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner))
            {
                using var pin = harness.Storage.PageManager.GetPage(page);
                var body = pin.Page.AsBodySpan();
                if (!BTreeNode.IsCurrentFormat(body)) { continue; }
                var node = new BTreeNode(body);
                if (!node.IsLeaf || node.EntryCount == 0 || !node.GetKey(node.EntryCount - 1).SequenceEqual(term.Encoded.Span))
                { continue; }
                ReadOnlySpan<byte> payload = node.GetPayload(node.EntryCount - 1);
                ((ReadOnlySpan<byte>)body).Overlaps(payload, out int offset).ShouldBeTrue();
                using var writable = harness.Storage.OpenPageForWrite(damage, page, index.Latch);
                var target = writable.Page.AsBodySpan().Slice(offset, payload.Length);
                if (damageHeader) { target[0] = 0; }
                else { target[16..].Fill(0xff); }
                writable.MarkDirty();
                leafId = (long)page;
                break;
            }
        }
        finally { index.Latch.ExitWrite(); }
        leafId.ShouldBeGreaterThan(0);

        // Act
        await using var cursor = index.OpenCursor(PostingTestModel.View(), term);
        var error = await Should.ThrowAsync<IndexCorruptionException>(async () => { await cursor.MoveNextAsync(); });

        // Assert
        error.PageId.ShouldBe(leafId);
        error.Message.ShouldStartWith(IndexCorruptionException.ErrorCode);
        damage.Rollback();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: versions of one reference split a branch, prune and reuse their owned pages")]
    public async Task PruneAsync_ReferenceVersionsAcrossInternalSplit_ShouldKeepVisibleGenerationAndReuseEmptyNodes()
    {
        // Arrange: identical references force the order suffix into every branch
        // separator. Each historical snapshot should find exactly its own payload.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var key = IndexKey.FromInt64(9);
        const int versions = 3100;
        const ulong reference = ulong.MaxValue;
        var payload = new byte[PostingIndex.MaxPayloadLength];
        PostingTerm[] terms = [new(key, payload)];
        for (int first = 0; first < versions; first += 64)
        {
            using var bracket = harness.Storage.BeginTransaction();
            for (int version = first; version < Math.Min(first + 64, versions); version++)
            {
                var writer = PostingTestModel.View((ulong)version + 1);
                if (version != 0) { await index.DeleteAsync(bracket, writer, reference, terms); }
                BinaryPrimitives.WriteInt32LittleEndian(payload, version);
                await index.InsertAsync(bracket, writer, reference, version, terms);
            }
            bracket.Commit();
            if (first % 512 == 0) { harness.Storage.Checkpoint(); }
        }

        bool branchSplit = false;
        foreach (var page in harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner))
        {
            using var pin = harness.Storage.PageManager.GetPage(page);
            var body = pin.Page.AsBodySpan();
            if (!body[..4].SequenceEqual("PGST"u8) || body[5] != 1) { continue; }
            long child = BinaryPrimitives.ReadInt64LittleEndian(body[48..]);
            using var childPin = harness.Storage.PageManager.GetPage((PageId)child);
            if (childPin.Page.AsBodySpan()[5] == 1) { branchSplit = true; break; }
        }
        branchSplit.ShouldBeTrue();
        foreach (int selected in new[] { 0, 7, 8, 100, 1401, versions - 1 })
        {
            var snapshot = PostingTestModel.View(next: (ulong)selected + 2);
            index.GetDocumentLength(snapshot, reference).ShouldBe(selected);
            await using var cursor = index.OpenCursor(snapshot, key, reference);
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(reference);
            BinaryPrimitives.ReadInt32LittleEndian(cursor.CurrentPayload.Span).ShouldBe(selected);
            (await cursor.MoveNextAsync()).ShouldBeFalse();
        }
        int before = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);

        // Act: unlink empty leaves and branches, retaining them for reuse by this term.
        long previousPass = index.CompletedPrunePasses;
        int calls = 0;
        while (index.CompletedPrunePasses == previousPass && calls++ < before)
        { await harness.IndexManager.PruneAsync(new((ulong)versions + 2)); }

        // Assert: the surviving version remains addressable after root contraction.
        index.CompletedPrunePasses.ShouldBeGreaterThan(previousPass);
        calls.ShouldBeGreaterThan(1);
        index.GetCounters(key).PostingCount.ShouldBe(1L);
        index.GetDocumentLength(PostingTestModel.View(), reference).ShouldBe(versions - 1);
        using (var refill = harness.Storage.BeginTransaction())
        {
            var writer = PostingTestModel.View((ulong)versions + 2);
            for (ulong id = 0; id < 150; id++) { await index.InsertAsync(refill, writer, id, 1, terms); }
            refill.Commit();
        }
        harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner).ShouldBe(before);
        index.GetCounters(key).PostingCount.ShouldBe(151L);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), key)).Count.ShouldBe(151);
    }
}
