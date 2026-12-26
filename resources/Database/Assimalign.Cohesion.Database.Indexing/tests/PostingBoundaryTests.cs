using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingBoundaryTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: singleton and extreme references retain the largest term and positional payload")]
    public async Task InsertAsync_MaximumTermPayloadAndReferences_ShouldPreserveSeekAndUnsignedTermOrder()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var longest = new IndexKey(Enumerable.Repeat((byte)0xff, 1024).ToArray());
        var bytes = new byte[520];
        new Random(2047).NextBytes(bytes);
        var term = new PostingTerm(longest, bytes);
        var low = new IndexKey(new byte[] { 0x7f });
        var high = new IndexKey(new byte[] { 0x80 });
        var writer = await harness.BeginAsync();
        await index.InsertAsync(writer, 0, int.MaxValue, [new(low, default), term]);
        (await PostingTestModel.ReferencesAsync(index, writer.Snapshot, longest)).ShouldBe(new ulong[] { 0 });

        // Act
        await index.InsertAsync(writer, ulong.MaxValue, int.MaxValue, [new(high, default), term]);
        await index.InsertAsync(writer, 3, 0, []);
        await harness.CommitAsync(writer);

        // Assert
        var snapshot = PostingTestModel.View();
        (await PostingTestModel.ReferencesAsync(index, snapshot, longest)).ShouldBe(new ulong[] { 0, ulong.MaxValue });
        await using var seek = index.OpenCursor(snapshot, longest, 1);
        (await seek.MoveNextAsync()).ShouldBeTrue();
        seek.CurrentEntryReference.ShouldBe(ulong.MaxValue);
        seek.CurrentPayload.ToArray().ShouldBe(bytes);
        (await seek.MoveNextAsync()).ShouldBeFalse();
        (await PostingTestModel.ReferencesAsync(index, snapshot, longest, ulong.MaxValue)).ShouldBe(new ulong[] { ulong.MaxValue });
        index.EnumerateTerms(new(low, longest, false, false)).ShouldBe(new[] { high });
        index.EnumerateTerms(new(high, longest, true, true)).ShouldBe(new[] { high, longest });
        index.GetCounters(low).TotalDocumentLength.ShouldBe(2L * int.MaxValue);
        index.GetCounters(low).EntryCount.ShouldBe(3L);
        index.GetDocumentLength(snapshot, 3).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: the final posting fills an external leaf exactly before the next entry splits it")]
    public async Task InsertAsync_ExactLeafCapacity_ShouldSplitOnTheFollowingReference()
    {
        // Arrange: a one-byte delta, two one-byte fields and thirteen opaque bytes
        // per posting. The leaf's 8,064-byte stream has room for exactly 504 records.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var key = PostingTestModel.Term(3, new byte[13]);
        var writer = await harness.BeginAsync();
        for (ulong reference = 1; reference <= 504; reference++) { await index.InsertAsync(writer, reference, 1, [key]); }
        var fullLeaves = new List<long>();
        foreach (var page in harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner))
        {
            using var handle = harness.Storage.PageManager.GetPage(page);
            var body = handle.Page.AsBodySpan();
            if (body[..4].SequenceEqual("PGST"u8) && body[5] == 0 && BinaryPrimitives.ReadUInt16LittleEndian(body[6..]) == 504
                && BinaryPrimitives.ReadUInt16LittleEndian(body[8..]) == body.Length)
            {
                fullLeaves.Add(page);
            }
        }
        fullLeaves.Count.ShouldBe(1);
        int before = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);

        // Act
        await index.InsertAsync(writer, 505, 1, [key]);
        await harness.CommitAsync(writer);

        // Assert
        harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner).ShouldBeGreaterThan(before);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), key.Term))
            .ShouldBe(Enumerable.Range(1, 505).Select(value => (ulong)value));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: 32,768 distinct UTF-8 terms publish together as one document")]
    public async Task InsertAsync_LargeStrippedDocument_ShouldPublishOneWholeDocument()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        // All three-byte combinations of 32 non-NUL ASCII characters, in byte order.
        // These stripped lexemes occupy 98,304 bytes of the text-vector budget.
        var terms = new PostingTerm[32 * 32 * 32];
        for (int i = 0; i < terms.Length; i++)
        {
            byte[] spelling = [(byte)('A' + (i >> 10)), (byte)('A' + ((i >> 5) & 31)), (byte)('A' + (i & 31))];
            terms[i] = new PostingTerm(new IndexKey(spelling), default);
        }
        var tx = await harness.BeginAsync();
        var outside = await harness.Manager.BeginAsync();

        // Act
        await index.InsertAsync(tx, 42, terms.Length, terms);

        // Assert
        index.EnumerateTerms(IndexKeyRange.All).ShouldBe(terms.Select(t => t.Term));
        foreach (int i in new[] { 0, terms.Length / 2, terms.Length - 1 })
        {
            (await PostingTestModel.ReferencesAsync(index, outside.Snapshot, terms[i].Term)).ShouldBeEmpty();
            (await PostingTestModel.ReferencesAsync(index, tx.Snapshot, terms[i].Term)).ShouldBe(new ulong[] { 42 });
        }
        await harness.CommitAsync(tx);
        (await PostingTestModel.ReferencesAsync(index, outside.Snapshot, terms[^1].Term)).ShouldBeEmpty();
        await harness.Manager.CommitAsync(outside);
        var reader = await harness.Manager.BeginAsync();
        (await PostingTestModel.ReferencesAsync(index, reader.Snapshot, terms[^1].Term)).ShouldBe(new ulong[] { 42 });
        index.GetCounters(terms[^1].Term).ShouldBe(new PostingCounters(1, 1, terms.Length));
        await harness.Manager.CommitAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a term without postings is returned on request")]
    public async Task EnumerateTerms_AfterUndo_ShouldReturnTheEmptyTermOnRequest()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        PostingTerm[] terms = [PostingTestModel.Term(1), PostingTestModel.Term(2), PostingTestModel.Term(3)];
        var writer = PostingTestModel.View(10);
        PostingUndo inserted;
        using (var statement = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(statement, writer, 1, 2, [terms[0], terms[2]]);
            inserted = await index.InsertAsync(statement, writer, 2, 2, [terms[0], terms[1]]);
            statement.Commit();
        }

        // Act
        using (var undo = harness.Storage.BeginTransaction())
        {
            await index.UndoAsync(undo, inserted);
            undo.Commit();
        }

        // Assert
        index.EnumerateTerms(IndexKeyRange.All).ShouldBe([terms[0].Term, terms[2].Term]);
        index.EnumerateTerms(IndexKeyRange.All, includeEmpty: true).ShouldBe(terms.Select(term => term.Term));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting: invalid document terms fail before mutation")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task InsertAsync_InvalidDocument_ShouldRefuseBeforeChangingCountersOrDictionary(int scenario)
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        PostingTerm[] terms = scenario switch
        {
            0 => [new PostingTerm(new IndexKey(new byte[1025]), default)],
            1 => [PostingTestModel.Term(3, new byte[521])],
            2 => [PostingTestModel.Term(4), PostingTestModel.Term(3)],
            3 => [PostingTestModel.Term(3), PostingTestModel.Term(3)],
            _ => new PostingTerm[PostingIndex.MaxTerms + 1],
        };
        var writer = await harness.BeginAsync();

        var refusal = await Should.ThrowAsync<IndexException>(async () => await index.InsertAsync(writer, 1, 1, terms));
        if (scenario == 4)
        {
            // A valid one-byte spelling is a nonzero ASCII scalar. A two-byte spelling
            // is two such scalars or one scalar between U+0080 and U+07FF inclusive.
            const int one = 127;
            const int two = one * one + (0x800 - 0x80);
            const int three = ((1 << 20) - 1 - one - 2 * two) / 3;
            PostingIndex.MaxTerms.ShouldBe(one + two + three);
            refusal.Message.ShouldBe(ErrorMessages.PostingTermLimit);
        }
        index.GetCounters(PostingTestModel.Term(0).Term).EntryCount.ShouldBe(0L);
        index.EnumerateTerms(IndexKeyRange.All).ShouldBeEmpty();
        await harness.RollbackAsync(writer);
    }
}
