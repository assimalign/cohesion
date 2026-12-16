using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PostingTextEncodingTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Text encoding: UTF-8 scalar order and packed vector positions round trip")]
    public async Task Encode_ExplicitAndStrippedLexemes_ShouldRoundTrip()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var lexeme = TextLexeme.Create("café\U00010428", Enumerable.Range(1, 300)
            .Select(i => TextPosition.Create(i, (TextWeight)(i % 4))));
        var stripped = TextLexeme.Create("\uE000");

        var term = PostingTerm.Encode(lexeme);
        var emptyTerm = PostingTerm.Encode(stripped);

        term.Payload.Length.ShouldBe(512);
        BinaryPrimitives.ReadUInt16LittleEndian(term.Payload.Span).ShouldBe((ushort)0x4001);
        BinaryPrimitives.ReadUInt16LittleEndian(term.Payload.Span[^2..]).ShouldBe((ushort)256);
        var text = PostingTextCodec.DecodeKey(index, term.Term);
        text.ShouldBe(lexeme.Text);
        PostingTextCodec.Decode(index, text, term.Payload.Span).ShouldBe(lexeme);
        emptyTerm.Payload.IsEmpty.ShouldBeTrue();
        PostingTextCodec.Decode(index, stripped.Text, emptyTerm.Payload.Span).ShouldBe(stripped);
        emptyTerm.Term.CompareTo(PostingTerm.EncodeKey("\U00010000")).ShouldBeLessThan(0);
        PostingTerm.GetDocumentLength(TextVector.Create([stripped, lexeme])).ShouldBe(257);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Text encoding: invalid spellings and overlong UTF-8 keys have a coded refusal")]
    public void EncodeKey_InvalidOrOverlongText_ShouldRefuse()
    {
        PostingTerm.EncodeKey(new string('é', 512)).Length.ShouldBe(1024);
        foreach (string invalid in new[] { "", "x\0", "\uDC00", new string('é', 513) })
        {
            Should.Throw<IndexException>(() => PostingTerm.EncodeKey(invalid)).Message.ShouldStartWith("CK06107");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Text query: operands longer than the dictionary key limit have no postings")]
    public async Task OpenScan_OverlongOperand_ShouldPreserveOtherAlternatives()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = await harness.BeginAsync();
        var vector = TextVector.Create([TextLexeme.Create("word")]);
        await index.InsertAsync(writer, 8, 1, [PostingTerm.Encode(vector.Lexemes[0])]);
        await harness.CommitAsync(writer);

        foreach (bool prefix in new[] { false, true })
        {
            var absent = TextQueryNode.Create(new string('é', 513), isPrefix: prefix);
            var query = TextQuery.Create(TextQueryNode.Create(TextQueryKind.Or, absent, TextQueryNode.Create("word")));
            await using var scan = index.OpenScan(PostingTestModel.View(), query);
            (await scan.MoveNextAsync()).ShouldBe(query.Matches(vector));
            scan.CurrentEntryReference.ShouldBe(8UL);
            (await scan.MoveNextAsync()).ShouldBeFalse();
            scan.StoppedAtBound.ShouldBeFalse();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Top k: normalization uses the whole visible length")]
    public async Task FindTopK_NormalizationFlags_ShouldMatchTheCompleteVector()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = await harness.BeginAsync();
        var query = TextQuery.Create(TextQueryNode.Create("x"));
        var terms = new[] { TextLexeme.Create("x", [TextPosition.Create(1, TextWeight.A), TextPosition.Create(5)]),
            TextLexeme.Create("y"), TextLexeme.Create("z", [TextPosition.Create(3)]) };
        var vector = TextVector.Create(terms);
        var encoded = terms.Select(PostingTerm.Encode).ToArray();
        await index.InsertAsync(writer, 7, PostingTerm.GetDocumentLength(vector), encoded);
        await harness.CommitAsync(writer);
        var snapshot = PostingTestModel.View();
        foreach (bool cover in new[] { false, true })
        {
            for (int i = 0; i < 8; i++)
            {
                var flags = (TextRankNormalization)(i & 3) | ((i & 4) == 0 ? TextRankNormalization.None : TextRankNormalization.RankPlusOne)
                    | TextRankNormalization.MeanHarmonicExtentDistance;
                if (cover && (i & 3) != 0) { continue; }
                var result = index.FindTopK(snapshot, query, 3, normalization: flags, coverDensity: cover);
                result.StoppedAtBound.ShouldBeFalse();
                float expected = cover ? query.RankCoverDensity(vector, flags) : query.Rank(vector, flags);
                result.Matches.ShouldBe(new PostingMatch[] { new(7, expected, false) });
            }
        }
        foreach (var flags in new[] { TextRankNormalization.UniqueWordCount, TextRankNormalization.LogUniqueWordCount })
        {
            Should.Throw<IndexException>(() => index.FindTopK(snapshot, query, 1, normalization: flags))
                .Message.ShouldStartWith("CK06105");
        }
        Should.Throw<IndexException>(() => index.FindTopK(snapshot, query, 1, normalization: TextRankNormalization.DocumentLength,
            coverDensity: true)).Message.ShouldStartWith("CK06105");
        var stopped = index.FindTopK(snapshot, query, int.MaxValue, memoryLimitBytes: 100_000);
        stopped.StoppedAtBound.ShouldBeTrue();
        stopped.Matches.ShouldBeEmpty();
    }
}
