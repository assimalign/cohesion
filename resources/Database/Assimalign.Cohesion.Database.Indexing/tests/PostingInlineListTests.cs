using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PostingInlineListTests
{
    private const int stateHeader = 16;
    private const ulong writer = 10;

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: Should keep a list in the dictionary until it is longer than 1,024 bytes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsertAsync_GrowingList_ShouldMoveToAPageAfterTheLimit(bool descending)
    {
        // Arrange: a record takes 8 bytes, one each for its distance, its length and its writer and 5 for the
        // payload. 126 records fill the 1,008 bytes behind the header.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var word = PostingTestModel.Term(5, new byte[5]);
        ulong[] references = Enumerable.Range(1, 127).Select(i => (ulong)i).ToArray();
        if (descending) { Array.Reverse(references); }

        // Act
        await InsertAsync(harness, index, references[..126], word);
        byte[] last = Value(harness, word.Term);
        int pages = PostingPages(harness);
        await InsertAsync(harness, index, references[126..], word);

        // Assert
        last.Length.ShouldBe(BTreeIndex.MaxPayloadLength);
        last[5].ShouldBe((byte)0);
        Value(harness, word.Term)[5].ShouldBe((byte)1);
        PostingPages(harness).ShouldBe(pages + 1);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe(references.Order());
        index.GetCounters(word.Term).PostingCount.ShouldBe(127);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: Should leave room behind a list that grew and use it for the next postings")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsertAsync_GrowingList_ShouldRarelyChangeTheLengthOfTheEntry(bool descending)
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var word = PostingTestModel.Term(5, new byte[5]);
        var lengths = new List<int>();

        // Act: the first record has a distance of two bytes from zero.
        for (int i = 1; i <= 125; i++)
        {
            await InsertAsync(harness, index, [(ulong)(1000 + (descending ? 126 - i : i))], word);
            byte[] value = Value(harness, word.Term);
            lengths.Add(value.Length);
            value.AsSpan(stateHeader + 1 + i * 8).ContainsAnyExcept((byte)0).ShouldBeFalse();
        }

        // Assert: the entry of the first posting has no room. Each later one takes an eighth more than it needs.
        lengths[0].ShouldBe(25);
        lengths[1].ShouldBe((25 + 8) * 9 / 8);
        lengths.ShouldBe(lengths.Order());
        lengths[^1].ShouldBe(BTreeIndex.MaxPayloadLength);
        lengths.Distinct().Count().ShouldBeInRange(20, 35);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: Should change a list in place when its postings freeze and shorten it when most of them are gone")]
    public async Task PruneAsync_InlineList_ShouldKeepItsLengthUntilHalfIsFree()
    {
        // Arrange: a sorted build leaves no room behind the 100 records.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var word = PostingTestModel.Term(5, new byte[5]);
        ulong[] references = Enumerable.Range(1, 100).Select(i => (ulong)i).ToArray();
        index.BulkBuild(PostingTestModel.View(writer), references.Select(reference => (reference, 1)),
            references.Select(reference => (word.Term, reference, word.Payload))).Sum().ShouldBe(200);
        int built = Value(harness, word.Term).Length;

        // Act
        await PruneAsync(harness, index, writer + 1);
        byte[] frozen = Value(harness, word.Term);
        await DeleteAsync(harness, index, references[..40], word);
        await PruneAsync(harness, index, 21);
        int more = Value(harness, word.Term).Length;
        await DeleteAsync(harness, index, references[40..90], word);
        await PruneAsync(harness, index, 21);
        byte[] few = Value(harness, word.Term);

        // Assert: a frozen record has no writer and takes 7 bytes.
        built.ShouldBe(stateHeader + 100 * 8);
        frozen.Length.ShouldBe(built);
        frozen.AsSpan(stateHeader + 100 * 7).ContainsAnyExcept((byte)0).ShouldBeFalse();
        more.ShouldBe(built);
        few.Length.ShouldBe(stateHeader + 10 * 7);
        PostingPages(harness).ShouldBe(0);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe(references[90..]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: Should report damage in the room behind a list")]
    [InlineData(500UL)]
    [InlineData(2UL)]
    public async Task InsertAsync_DataBehindTheList_ShouldReportItsLeaf(ulong reference)
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var word = PostingTestModel.Term(5, new byte[5]);
        await InsertAsync(harness, index, Enumerable.Range(1, 20).Select(i => (ulong)i * 10), word);
        long leaf = Find(harness, word.Term, value =>
        {
            value[^1].ShouldBe((byte)0);
            value[^1] = 1;
        });

        // Act
        var error = await Should.ThrowAsync<IndexCorruptionException>(() => InsertAsync(harness, index, [reference], word));

        // Assert
        error.PageId.ShouldBe(leaf);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: Should report a posting page that is longer than its records")]
    public async Task InsertAsync_PageWithAnotherLength_ShouldReportThePage()
    {
        // Arrange: a zero byte behind the records is free room in the dictionary, but not on a posting page.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var word = PostingTestModel.Term(5, new byte[5]);
        await InsertAsync(harness, index, Enumerable.Range(1, 200).Select(i => (ulong)i * 2), word);
        var damaged = new List<long>();
        foreach (var page in harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner))
        {
            using var pin = harness.Storage.PageManager.GetPage(page);
            var body = pin.Page.AsBodySpan();
            if (!body.StartsWith("PGST"u8)) { continue; }
            body[BinaryPrimitives.ReadUInt16LittleEndian(body[8..])].ShouldBe((byte)0);
            BinaryPrimitives.WriteUInt16LittleEndian(body[8..], (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(body[8..]) + 1));
            damaged.Add((long)page);
        }

        // Act
        var error = await Should.ThrowAsync<IndexCorruptionException>(() => InsertAsync(harness, index, [201], word));

        // Assert
        damaged.ShouldContain(error.PageId);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: Should keep the undo floor behind the free room of a list")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoAsync_ListWithRoom_ShouldKeepPostingsAndFloor(bool descending)
    {
        // Arrange: 20 postings, the last of them by a transaction that is undone.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var word = PostingTestModel.Term(5, new byte[5]);
        ulong[] references = Enumerable.Range(201, 20).Select(i => (ulong)i).ToArray();
        ulong[] more = Enumerable.Range(descending ? 1 : 221, 130).Select(i => (ulong)i).ToArray();
        if (descending) { Array.Reverse(more); }
        await InsertAsync(harness, index, references[..19], word);
        PostingUndo undo;
        using (var bracket = harness.Storage.BeginTransaction())
        {
            undo = await index.InsertAsync(bracket, PostingTestModel.View(11), 220, 1, [word]);
            bracket.Commit();
        }
        int before = Value(harness, word.Term).Length;

        // Act: a record after the undo takes 9 bytes, one of them for its version ordinal.
        // 19 records of 8 bytes, a longer first distance and 93 records fill the 992 bytes beside header and floor.
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.UndoAsync(bracket, undo);
            bracket.Commit();
        }
        byte[] undone = Value(harness, word.Term);
        await InsertAsync(harness, index, [220, .. more[..92]], word);
        byte[] full = Value(harness, word.Term);
        await InsertAsync(harness, index, more[92..], word);

        // Assert
        undone.Length.ShouldBe(before);
        undone[6].ShouldBe((byte)1);
        BinaryPrimitives.ReadUInt64LittleEndian(undone.AsSpan(undone.Length - 16)).ShouldBe(1UL);
        BinaryPrimitives.ReadUInt64LittleEndian(undone.AsSpan(undone.Length - 8)).ShouldBe(11UL);
        full.Length.ShouldBe(BTreeIndex.MaxPayloadLength);
        BinaryPrimitives.ReadUInt64LittleEndian(full.AsSpan(^16)).ShouldBe(1UL);
        Value(harness, word.Term)[5].ShouldBe((byte)1);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), word.Term)).ShouldBe(references.Concat(more).Order());
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: Should add a last posting without reading the list into objects")]
    public async Task InsertAsync_LastPosting_ShouldNotMaterializeTheList()
    {
        // Arrange: lists of 10 and of 100 records with room for one more.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var few = PostingTestModel.Term(5, new byte[5]);
        var many = PostingTestModel.Term(6, new byte[5]);
        await InsertAsync(harness, index, Enumerable.Range(1, 10).Select(i => (ulong)i), few);
        await InsertAsync(harness, index, Enumerable.Range(11, 100).Select(i => (ulong)i), many);

        // Act: the first posting of a bracket pays for the pages that the bracket keeps.
        using var bracket = harness.Storage.BeginTransaction();
        foreach (var word in new[] { few, many }) { await index.InsertAsync(bracket, PostingTestModel.View(writer), word == few ? 200UL : 201UL, 1, [word]); }
        long before = GC.GetAllocatedBytesForCurrentThread();
        await index.InsertAsync(bracket, PostingTestModel.View(writer), 202, 1, [few]);
        long middle = GC.GetAllocatedBytesForCurrentThread();
        await index.InsertAsync(bracket, PostingTestModel.View(writer), 203, 1, [many]);
        long after = GC.GetAllocatedBytesForCurrentThread();
        bracket.Commit();

        // Assert: the longer entry is copied, but its records do not become objects of 56 bytes each.
        (after - middle).ShouldBeLessThan(middle - before + 90 * 56);
    }

    private static async Task InsertAsync(IndexTestHarness harness, PostingIndex index, IEnumerable<ulong> references, PostingTerm word)
    {
        using var bracket = harness.Storage.BeginTransaction();
        foreach (ulong reference in references) { await index.InsertAsync(bracket, PostingTestModel.View(writer), reference, 1, [word]); }
        bracket.Commit();
    }

    private static async Task DeleteAsync(IndexTestHarness harness, PostingIndex index, IEnumerable<ulong> references, PostingTerm word)
    {
        using var bracket = harness.Storage.BeginTransaction();
        foreach (ulong reference in references) { await index.DeleteAsync(bracket, PostingTestModel.View(20), reference, [word]); }
        bracket.Commit();
    }

    private static async Task PruneAsync(IndexTestHarness harness, PostingIndex index, ulong bound)
    {
        long previous = index.CompletedPrunePasses;
        while (index.CompletedPrunePasses == previous) { await harness.IndexManager.PruneAsync(new(bound), CancellationToken.None); }
    }

    private static byte[] Value(IndexTestHarness harness, IndexKey key)
    {
        byte[] found = [];
        Find(harness, key, value => found = value.ToArray());
        return found;
    }

    private static int PostingPages(IndexTestHarness harness)
    {
        int pages = 0;
        foreach (var page in harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner))
        {
            using var pin = harness.Storage.PageManager.GetPage(page);
            if (pin.Page.AsBodySpan().StartsWith("PGST"u8)) { pages++; }
        }
        return pages;
    }

    private static long Find(IndexTestHarness harness, IndexKey key, SpanAction visit)
    {
        foreach (var page in harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner))
        {
            using var pin = harness.Storage.PageManager.GetPage(page);
            var body = pin.Page.AsBodySpan();
            if (!BTreeNode.IsCurrentFormat(body)) { continue; }
            var node = new BTreeNode(body);
            for (int slot = 0; node.IsLeaf && slot < node.EntryCount; slot++)
            {
                if (!node.GetKey(slot).SequenceEqual(key.Encoded.Span)) { continue; }
                visit(node.GetPayload(slot));
                return (long)page;
            }
        }
        throw new InvalidOperationException("The dictionary has no such term.");
    }

    private delegate void SpanAction(Span<byte> value);
}
