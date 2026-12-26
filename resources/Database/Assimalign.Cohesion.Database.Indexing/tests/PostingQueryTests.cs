using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingQueryTests
{
    private static readonly string[] _vocabulary = ["a", "ab", "ac", "ad", "ae", "af", "ag", "ah", "b", "ba", "c", "é", "𐐨"];
    private readonly ITestOutputHelper _output;

    public PostingQueryTests(ITestOutputHelper output) { _output = output; }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Generated posting scans and ranks agree with document-local text evaluation")]
    [InlineData(162631)]
    [InlineData(162632)]
    [InlineData(162633)]
    public async Task OpenScan_RandomCorpus_ShouldMatchVectorOracle(int seed)
    {
        // Arrange independent complete vectors, including stripped lexemes and coincident positions.
        _output.WriteLine($"Corpus and query seed {seed}, 700 queries.");
        var random = new Random(seed);
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var documents = new SortedDictionary<ulong, TextVector>();
        using (var write = harness.Storage.BeginTransaction())
        {
            for (int i = 0; i < 24; i++)
            {
                ulong reference = i == 23 ? ulong.MaxValue : (ulong)i * 7;
                var lexemes = new List<TextLexeme>();
                foreach (string word in _vocabulary)
                {
                    if (random.Next(3) != 0) { continue; }
                    int count = random.Next(7);
                    lexemes.Add(TextLexeme.Create(word, Enumerable.Range(0, count)
                        .Select(_ => TextPosition.Create(random.Next(1, 14), (TextWeight)random.Next(4)))));
                }
                var vector = TextVector.Create(lexemes);
                documents.Add(reference, vector);
                await index.InsertAsync(write, PostingTestModel.View(10), reference, PostingTerm.GetDocumentLength(vector),
                    vector.Lexemes.Select(PostingTerm.Encode).ToArray(), CancellationToken.None);
            }
            write.Commit();
        }

        // Act / Assert against only the original documents, never the index's projection.
        var reader = PostingTestModel.View();
        for (int i = 0; i < 700; i++)
        {
            var query = TextQuery.Create(Node(random, 3));
            string context = $"seed {seed}, trial {i}, {query}";
            var matches = documents.Where(pair => query.Matches(pair.Value)).ToArray();
            await using var scan = index.OpenScan(reader, query);
            var actual = new List<ulong>();
            while (await scan.MoveNextAsync(CancellationToken.None))
            {
                scan.RequiresRecheck.ShouldBeFalse();
                actual.Add(scan.CurrentEntryReference);
            }
            scan.StoppedAtBound.ShouldBeFalse(context);
            actual.ShouldBe(matches.Select(pair => pair.Key), context);
            if (i % 7 != 0) { continue; }

            bool cover = (i & 1) != 0;
            var normalization = cover ? TextRankNormalization.RankPlusOne | TextRankNormalization.MeanHarmonicExtentDistance :
                (i % 3 == 0 ? TextRankNormalization.None : TextRankNormalization.DocumentLength | TextRankNormalization.LogDocumentLength | TextRankNormalization.RankPlusOne);
            int k = random.Next(1, 9);
            var top = index.FindTopK(reader, query, k, int.MaxValue, 64L << 20, normalization: normalization, coverDensity: cover);
            top.StoppedAtBound.ShouldBeFalse(context);
            var ranked = matches.Select(pair => new PostingMatch(pair.Key,
                cover ? query.RankCoverDensity(pair.Value, normalization) : query.Rank(pair.Value, normalization), false))
                .OrderByDescending(hit => hit.Rank).ThenBy(hit => hit.EntryReference).Take(k);
            top.Matches.ShouldBe(ranked, context);
        }
    }

    private static TextQueryNode Node(Random random, int depth)
    {
        if (depth == 0 || random.Next(3) == 0)
        {
            return TextQueryNode.Create(_vocabulary[random.Next(_vocabulary.Length)],
                random.Next(3) == 0 ? (TextWeightMask)random.Next(1, 16) : TextWeightMask.None, random.Next(4) == 0);
        }
        var left = Node(random, depth - 1);
        var right = Node(random, depth - 1);
        return random.Next(6) switch
        {
            0 => TextQueryNode.Create(TextQueryKind.Or, left, right),
            1 => TextQueryNode.Create(TextQueryKind.And, left, TextQueryNode.Create(TextQueryKind.Not, right)),
            2 => TextQueryNode.Create(TextQueryKind.And, left, right),
            3 => TextQueryNode.Create(TextQueryKind.Optional, left, right),
            4 => TextQueryNode.Create(TextQueryKind.Phrase, left, left, random.Next(4)),
            _ => TextQueryNode.Create(TextQueryKind.Phrase, left, right, random.Next(4)),
        };
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A removed stop word and the final retained position control phrase eligibility")]
    public async Task OpenScan_PhraseGapsAndPositionCutoff_ShouldUseRetainedPositions()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var repeated = TextLexeme.Create("a", Enumerable.Range(1, 300).Select(i => TextPosition.Create(i)));
        var term = PostingTerm.Encode(repeated);
        term.Payload.Length.ShouldBe(512);
        var vectors = new[]
        {
            TextVector.Create([repeated, TextLexeme.Create("b", [TextPosition.Create(257)])]),
            TextVector.Create([repeated, TextLexeme.Create("b", [TextPosition.Create(258)])]),
            TextAnalyzer.English.Analyze("red and blue"),
            TextAnalyzer.English.Analyze("red blue"),
        };
        var writer = await harness.BeginAsync();
        for (int i = 0; i < vectors.Length; i++)
        {
            await index.InsertAsync(writer, (ulong)i, PostingTerm.GetDocumentLength(vectors[i]),
                vectors[i].Lexemes.Select(PostingTerm.Encode).ToArray(), CancellationToken.None);
        }
        await harness.CommitAsync(writer);
        foreach (var query in new[] { TextQuery.ParseLiteral("a <-> b"), TextQuery.ParseLiteral("a <2> b"),
            TextQuery.ParseLiteral("a <-> a"), TextQuery.ParsePhrase(TextAnalyzer.English, "red and blue") })
        {
            var actual = new List<ulong>();
            await using var scan = index.OpenScan(PostingTestModel.View(), query);
            while (await scan.MoveNextAsync(CancellationToken.None)) { actual.Add(scan.CurrentEntryReference); }
            actual.ShouldBe(Enumerable.Range(0, vectors.Length).Where(i => query.Matches(vectors[i])).Select(i => (ulong)i), query.ToString());
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A malformed position list is opaque to Boolean reads and corruption to positional reads")]
    public async Task OpenScan_OpaquePayload_ShouldDecodeOnlyForPositionSensitiveQueries()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = await harness.BeginAsync();
        byte[][] invalid = [[1], [0, 192], [1, 0, 1, 64], [2, 0, 1, 0], new byte[514]];
        for (int i = 0; i < invalid.Length; i++)
        {
            await index.InsertAsync(writer, (ulong)i, 1, [new PostingTerm(PostingTerm.EncodeKey("a"), invalid[i])], CancellationToken.None);
        }
        // The raw byte prefix also selects a key which has no Unicode spelling.
        await index.InsertAsync(writer, 100, 1, [new PostingTerm(new IndexKey(new byte[] { 97, 255 }), new byte[] { 3 })], CancellationToken.None);
        await harness.CommitAsync(writer);
        var reader = PostingTestModel.View();
        await using (var scan = index.OpenScan(reader, TextQuery.ParseLiteral("(a | b) & a:* & !c")))
        {
            for (int i = 0; i < invalid.Length; i++)
            {
                (await scan.MoveNextAsync(CancellationToken.None)).ShouldBeTrue();
                scan.CurrentEntryReference.ShouldBe((ulong)i);
            }
            (await scan.MoveNextAsync(CancellationToken.None)).ShouldBeFalse();
        }
        await using (var raw = index.OpenScan(reader, TextQuery.ParseLiteral("a:*"), startReference: 100))
        {
            (await raw.MoveNextAsync(CancellationToken.None)).ShouldBeTrue();
            raw.CurrentEntryReference.ShouldBe(100UL);
        }
        for (int i = 0; i < invalid.Length; i++)
        {
            await using var scan = index.OpenScan(reader, TextQuery.ParseLiteral("a:A"), startReference: (ulong)i);
            var error = await Should.ThrowAsync<IndexCorruptionException>(async () => await scan.MoveNextAsync(CancellationToken.None));
            error.Message.ShouldContain("CK06102");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Repeated wide prefixes merge positions across every expansion at the cap")]
    public async Task OpenScan_RepeatedPrefixAtDefaultCap_ShouldAgreeWithVectorOracle()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = await harness.BeginAsync();
        var vectors = new TextVector[4];
        for (int document = 0; document < vectors.Length; document++)
        {
            var lexemes = new List<TextLexeme>();
            for (int term = 0; term < 128; term++)
            {
                string spelling = "prefix" + term.ToString("D3", CultureInfo.InvariantCulture);
                var position = TextPosition.Create(1 + term * (document + 1), (TextWeight)(term % 4));
                lexemes.Add(TextLexeme.Create(spelling, [position]));
            }
            var vector = vectors[document] = TextVector.Create(lexemes);
            await index.InsertAsync(writer, (ulong)document, PostingTerm.GetDocumentLength(vector),
                vector.Lexemes.Select(PostingTerm.Encode).ToArray(), CancellationToken.None);
        }
        await harness.CommitAsync(writer);
        var query = TextQuery.ParseLiteral("prefix:*D <2> prefix:*C");
        var expected = Enumerable.Range(0, vectors.Length).Where(i => query.Matches(vectors[i])).Select(i => (ulong)i).ToArray();
        expected.ShouldBe(new ulong[] { 1 });
        await using var scan = index.OpenScan(PostingTestModel.View(), query);
        var actual = new List<ulong>();
        while (await scan.MoveNextAsync(CancellationToken.None)) { actual.Add(scan.CurrentEntryReference); }
        scan.StoppedAtBound.ShouldBeFalse();
        actual.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Prefix expansion, budgets, negative queries and cancellation are observable")]
    public async Task OpenScan_PrefixAndEvaluationLimits_ShouldRefuseOrStop()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = await harness.BeginAsync();
        for (int i = 0; i < 12; i++)
        {
            var lexeme = TextLexeme.Create("term" + i, [TextPosition.Create(3, TextWeight.A)]);
            await index.InsertAsync(writer, (ulong)i, 1, [PostingTerm.Encode(lexeme)], CancellationToken.None);
        }
        await harness.CommitAsync(writer);
        var query = TextQuery.ParseLiteral("ter:*");
        var reader = PostingTestModel.View();
        async Task<int> Count(int terms = 12, int visits = 100)
        {
            await using var scan = index.OpenScan(reader, query, prefixTermLimit: terms, prefixVisitLimit: visits);
            int count = 0;
            while (await scan.MoveNextAsync(CancellationToken.None)) { count++; }
            scan.StoppedAtBound.ShouldBeFalse();
            return count;
        }
        (await Count()).ShouldBe(12);
        (await Should.ThrowAsync<IndexException>(() => Count(11))).Message.ShouldContain("CK06103");
        (await Should.ThrowAsync<IndexException>(() => Count(visits: 1))).Message.ShouldContain("CK06103");
        foreach (bool memory in new[] { false, true })
        {
            await using var scan = index.OpenScan(reader, query, visitLimit: memory ? 100 : 1, memoryLimitBytes: memory ? 1 : 16L << 20);
            while (await scan.MoveNextAsync(CancellationToken.None)) { }
            scan.StoppedAtBound.ShouldBeTrue();
        }
        await using var cancel = index.OpenScan(reader, query);
        (await cancel.MoveNextAsync(CancellationToken.None)).ShouldBeTrue();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var exception = await Should.ThrowAsync<OperationCanceledException>(async () => await cancel.MoveNextAsync(canceled.Token));
        exception.CancellationToken.ShouldBe(canceled.Token);

        var negative = TextQuery.ParseLiteral("!term0");
        (await Should.ThrowAsync<IndexException>(async () =>
        {
            await using var scan = index.OpenScan(reader, negative);
            await scan.MoveNextAsync(CancellationToken.None);
        })).Message.ShouldContain("CK06104");
        var ties = index.FindTopK(reader, query, 4, 1000, 16L << 20);
        ties.Matches.Select(hit => hit.EntryReference).ShouldBe(new ulong[] { 0, 1, 2, 3 });
        var limited = index.FindTopK(reader, query, int.MaxValue, 100, 1024);
        limited.StoppedAtBound.ShouldBeTrue();

        // A prune removes the terms that no document contains any more, so an empty prefix
        // costs one seek.
        var remove = await harness.BeginAsync();
        for (int i = 0; i < 12; i++)
        {
            await index.DeleteAsync(remove, (ulong)i, [new PostingTerm(PostingTerm.EncodeKey("term" + i), default)], CancellationToken.None);
        }
        await harness.CommitAsync(remove);
        long previousPass = index.CompletedPrunePasses;
        for (int i = 0; i < 32 && index.CompletedPrunePasses == previousPass; i++)
        {
            await harness.IndexManager.PruneAsync(new(ulong.MaxValue), CancellationToken.None);
        }
        index.CompletedPrunePasses.ShouldBeGreaterThan(previousPass);
        (await Count(visits: 1)).ShouldBe(0);

        // Terms of a rolled back writer stay until the next prune. Walking them must consume
        // seeks even though the expansion has no populated terms.
        var undone = await harness.BeginAsync();
        var receipts = new List<PostingUndo>();
        for (int i = 0; i < 12; i++)
        {
            var lexeme = TextLexeme.Create("term" + i, [TextPosition.Create(3, TextWeight.A)]);
            receipts.Add(await index.InsertAsync(undone, (ulong)i, 1, [PostingTerm.Encode(lexeme)], CancellationToken.None));
        }
        await harness.LogicalRollbackAsync(undone, async bracket =>
        {
            foreach (var receipt in receipts) { await index.UndoAsync(bracket, receipt); }
        });
        (await Count()).ShouldBe(0);
        (await Should.ThrowAsync<IndexException>(() => Count(terms: 1, visits: 4))).Message.ShouldContain("CK06103");
    }
}

