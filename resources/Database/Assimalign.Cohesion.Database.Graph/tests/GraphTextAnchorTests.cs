using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphTextAnchorTests
{
    private const string contains = "MATCH (n:N) WHERE n.p CONTAINS $pattern RETURN n.k";

    private readonly ITestOutputHelper _output;

    public GraphTextAnchorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Text seek: Should go on with the rarest trigram wherever the pattern holds it (#1840)")]
    [InlineData("qqq common text", 0)]
    [InlineData("common qqq text", 0)]
    [InlineData("common text qqq", 0)]
    [InlineData("common qqq text", 500)]
    [InlineData("common qqq text", 997)]
    public async Task Execute_RareTrigram_ShouldReadFewPostingsAsync(string pattern, int firstRare)
    {
        // Arrange: 1,000 nodes hold every trigram of "common text", three of them hold the pattern.
        await using var engine = GraphDatabaseEngine.Create("text-anchor", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session, 0, Enumerable.Range(0, 1_000)
            .Select(k => k >= firstRare && k < firstRare + 3 ? pattern : "a common text and one more common text").ToArray());
        await session.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);

        // Act
        var rows = await GraphTextIndexTests.RowsAsync(session, contains, pattern);

        // Assert: 16 postings come before the first count. Only a rare first trigram has fewer.
        rows.Select(row => row[0]).ShouldBe([(long)firstRare, firstRare + 1L, firstRare + 2L]);
        session.LastStatementMetrics!.Physical.ShouldBe(pattern[0] == 'q' ? 3 : firstRare == 0 ? 16 : 19);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Text seek: Should count again as it reads on (#1840)")]
    [InlineData(63, 16 + 63)]
    [InlineData(64, 64 + 64)]
    [InlineData(255, 64 + 255)]
    [InlineData(256, 256 + 256)]
    [InlineData(600, 256 + 600)]
    public async Task Execute_LessRareTrigram_ShouldChangeAtALaterCountAsync(int rare, long expectedWork)
    {
        // Arrange: the nodes with the rarer trigram come last, so all of them are left at each count.
        await using var engine = GraphDatabaseEngine.Create("text-anchor-rounds", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session, 0, Enumerable.Range(0, 2_000).Select(k => k < 2_000 - rare ? "common" : "common qqq").ToArray());
        await session.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);

        // Act
        var rows = await GraphTextIndexTests.RowsAsync(session, contains, "common qqq");

        // Assert
        rows.Select(row => row[0]).ShouldBe(Enumerable.Range(2_000 - rare, rare).Select(k => (object?)(long)k));
        session.LastStatementMetrics!.Physical.ShouldBe(expectedWork);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Text seek: Should count what a trigram has left, not all it has (#1840)")]
    public async Task Execute_RareTrigramAlreadyPassed_ShouldCountTheRemainderAsync()
    {
        // Arrange: "qqq" has the fewest postings in all, but every one of them is ahead of the seek.
        // "zzz" has more postings and none of them is left after the first 16 nodes.
        await using var engine = GraphDatabaseEngine.Create("text-anchor-left", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session, 0, Enumerable.Range(0, 1_000).Select(k => k < 16 ? "common zzz" : k < 26 ? "common qqq" : "common").ToArray());
        await session.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);

        // Act
        var rows = await GraphTextIndexTests.RowsAsync(session, contains, "common qqq zzz");

        // Assert
        rows.ShouldBeEmpty();
        session.LastStatementMetrics!.Physical.ShouldBe(16);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Text seek: Should choose the fewest of several rarer trigrams (#1840)")]
    [InlineData("common qqq zzz")]
    [InlineData("common zzz qqq")]
    public async Task Execute_SeveralRarerTrigrams_ShouldReadTheFewestAsync(string pattern)
    {
        // Arrange: three nodes hold the pattern and 40 more hold "zzz".
        await using var engine = GraphDatabaseEngine.Create("text-anchor-fewest", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session, 0, Enumerable.Range(0, 1_000).Select(k => k >= 997 ? pattern : k >= 900 && k < 940 ? "common zzz" : "common").ToArray());
        await session.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);

        // Act
        var rows = await GraphTextIndexTests.RowsAsync(session, contains, pattern);

        // Assert
        rows.Select(row => row[0]).ShouldBe([997L, 998L, 999L]);
        session.LastStatementMetrics!.Physical.ShouldBe(16 + 3);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Text seek: Should count the other trigrams when changed nodes fill the count of its own (#1840)")]
    public async Task Execute_ChangedNodesAhead_ShouldStillCountTheOthersAsync()
    {
        // Arrange: an open snapshot keeps the postings of 384 changed nodes, which come right after the first 16.
        await using var engine = GraphDatabaseEngine.Create("text-anchor-changed", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session, 0, Enumerable.Range(0, 1_000).Select(k => k < 997 ? "common" : "common qqq").ToArray());
        await session.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);
        await using var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        (await GraphTextIndexTests.RowsAsync(reader, contains, "common qqq")).Count.ShouldBe(3);
        await session.ExecuteAsync("MATCH (n:N) WHERE n.k >= 16 AND n.k < 400 SET n.p = 'other'", cancellationToken: CancellationToken.None);

        // Act
        var rows = await GraphTextIndexTests.RowsAsync(session, contains, "common qqq");

        // Assert
        rows.Select(row => row[0]).ShouldBe([997L, 998L, 999L]);
        session.LastStatementMetrics!.Physical.ShouldBe(16 + 3);
        await snapshot.CommitAsync(CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Text seek: Should keep the first trigram when no other is rarer (#1840)")]
    [InlineData("common text", "common text")]
    [InlineData("aaaaaaaa", "aaaaaaa")]
    [InlineData("the", "the")]
    public async Task Execute_EqualTrigrams_ShouldReadTheFirstToItsEndAsync(string value, string pattern)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("text-anchor-equal", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session, 0, Enumerable.Repeat(value, 500).ToArray());
        await session.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);

        // Act
        var rows = await GraphTextIndexTests.RowsAsync(session, contains, pattern);

        // Assert
        rows.Select(row => row[0]).ShouldBe(Enumerable.Range(0, 500).Select(k => (object?)(long)k));
        session.LastStatementMetrics!.Physical.ShouldBe(500);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Text seek: Should read no more than a LIMIT needs (#1840)")]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(100)]
    public async Task Execute_Limit_ShouldReadOnlyItsRowsAsync(int limit)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("text-anchor-limit", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session, 0, Enumerable.Repeat("common text", 500).ToArray());
        await session.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);

        // Act
        var rows = await GraphTextIndexTests.RowsAsync(session, $"{contains} LIMIT {limit}", "common text");

        // Assert
        rows.Count.ShouldBe(limit);
        session.LastStatementMetrics!.Physical.ShouldBe(limit);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Text seek: Should answer a long pattern whether or not a count sees its rarest trigram (#1840)")]
    [InlineData(303, true)]
    [InlineData(150, false)]
    public async Task Execute_LongPattern_ShouldKeepItsRowsAsync(int position, bool counted)
    {
        // Arrange: every node shares a text of 303 different trigrams, and one node differs in one place.
        // The sample always holds the last trigram. It holds one of twenty of the trigrams between.
        await using var engine = GraphDatabaseEngine.Create("text-anchor-long", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string shared = GraphTextIndexTests.UniqueAscii(303);
        string pattern = shared.Insert(position, "#");
        await InsertAsync(session, 0, Enumerable.Range(0, 300).Select(k => k == 200 ? pattern : shared).ToArray());
        await session.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);
        bool sampled = GraphTextTrigrams.Sample(pattern).Except(GraphTextTrigrams.Keys(shared, CancellationToken.None).Select(Packed)).Any();

        // Act
        var rows = await GraphTextIndexTests.RowsAsync(session, contains, pattern);

        // Assert
        rows.ShouldHaveSingleItem()[0].ShouldBe(200L);
        sampled.ShouldBe(counted);
        session.LastStatementMetrics!.Physical.ShouldBe(counted ? 17 : 300);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Text seek: Should count only what its snapshot sees (#1840)")]
    [InlineData(30, 16)]
    [InlineData(6_000, 400)]
    public async Task Execute_NewerPostings_ShouldStayOutOfAnOlderSnapshotAsync(int newer, long expectedWork)
    {
        // Arrange: the older snapshot sees no "qqq". Newer postings use up the limit of a count,
        // so few of them leave the count complete and many of them leave the seek as it is.
        await using var engine = GraphDatabaseEngine.Create("text-anchor-snapshot", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        await writer.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);
        await InsertAsync(writer, 0, Enumerable.Repeat("common text", 400).ToArray());
        await using var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        (await GraphTextIndexTests.RowsAsync(reader, contains, "common text")).Count.ShouldBe(400);
        await InsertAsync(writer, 1_000, Enumerable.Repeat("common text qqq", newer).ToArray());

        // Act
        var older = await GraphTextIndexTests.RowsAsync(reader, contains, "common text qqq");
        long olderWork = reader.LastStatementMetrics!.Physical;
        var current = await GraphTextIndexTests.RowsAsync(writer, contains, "common text qqq");

        // Assert
        older.ShouldBeEmpty();
        olderWork.ShouldBe(expectedWork);
        current.Count.ShouldBe(newer);
        writer.LastStatementMetrics!.Physical.ShouldBeLessThanOrEqualTo(400 + newer);
        await snapshot.CommitAsync(CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Text seek: Should give a label scan's rows in a label scan's order after any writes (#1840)")]
    [InlineData(1840)]
    [InlineData(1841)]
    [InlineData(1842)]
    [InlineData(1843)]
    public async Task Execute_RandomWrites_ShouldEqualTheLabelScanAsync(int seed)
    {
        // Arrange: the same writes run with and without a text index, in transactions of which a third roll back.
        await using var engine = GraphDatabaseEngine.Create("text-anchor-random", GraphTextIndexTests.Quiet());
        var indexed = await engine.CreateDatabaseAsync("indexed", CancellationToken.None);
        var plain = await engine.CreateDatabaseAsync("plain", CancellationToken.None);
        await using var seek = await indexed.CreateSessionAsync(CancellationToken.None);
        await using var scan = await plain.CreateSessionAsync(CancellationToken.None);
        await seek.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);
        var random = new Random(seed);
        string[] words = ["common ", "comma ", "text ", "tent ", "aaaa", "qq", "😀😀", "é", "zebra "];
        string Text(int most) => string.Concat(Enumerable.Range(0, random.Next(1, most)).Select(_ => words[(int)(words.Length * Math.Pow(random.NextDouble(), 2))]));
        int nextKey = 0;
        int changed = 0;
        int statements = 0;

        // Act / Assert
        for (int round = 0; round < 30; round++)
        {
            await using var seekTransaction = await seek.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
            await using var scanTransaction = await scan.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
            var added = Enumerable.Range(0, 60).Select(_ => Text(12)).ToArray();
            await InsertAsync(seek, nextKey, added);
            await InsertAsync(scan, nextKey, added);
            nextKey += added.Length;
            string pattern = Text(5);
            string write = random.Next(3) switch
            {
                0 => "MATCH (n:N) WHERE n.p CONTAINS $pattern AND n.k % 3 = 0 SET n.p = n.p || 'text qq'",
                1 => "MATCH (n:N) WHERE n.p STARTS WITH $pattern AND n.k % 2 = 0 DETACH DELETE n",
                _ => "MATCH (n:N) WHERE n.p ENDS WITH $pattern SET n.p = 'zebra common'",
            };
            await seek.ExecuteAsync(write, GraphTextIndexTests.Bind(pattern), CancellationToken.None);
            await scan.ExecuteAsync(write, GraphTextIndexTests.Bind(pattern), CancellationToken.None);
            await CompareAsync("MATCH (n:N) RETURN n.k,n.p", null);
            for (int query = 0; query < 12; query++) { await CompareAsync(Query(), Text(6)); }
            if (random.Next(3) == 0)
            {
                await seekTransaction.RollbackAsync(CancellationToken.None);
                await scanTransaction.RollbackAsync(CancellationToken.None);
            }
            else
            {
                await seekTransaction.CommitAsync(CancellationToken.None);
                await scanTransaction.CommitAsync(CancellationToken.None);
            }
            await CompareAsync(Query(), Text(6));
        }
        changed.ShouldBeGreaterThan(50);
        _output.WriteLine($"seed={seed}; statements={statements}; read fewer postings than the first trigram has={changed}");

        string Query() => "MATCH (n:N) WHERE n.p " + new[] { "CONTAINS", "STARTS WITH", "ENDS WITH", "=" }[random.Next(4)] + " $pattern RETURN n.k,n.p"
            + (random.Next(4) == 0 ? " LIMIT 5" : "");

        async Task CompareAsync(string statement, string? pattern)
        {
            var expected = await GraphTextIndexTests.RowsAsync(scan, statement, pattern);
            var actual = await GraphTextIndexTests.RowsAsync(seek, statement, pattern);
            actual.Select(row => string.Join("|", row)).ShouldBe(expected.Select(row => string.Join("|", row)), $"seed={seed}; {statement}; {pattern}");
            statements++;
            if (pattern is null || statement.Contains("LIMIT", StringComparison.Ordinal)) { return; }
            long work = seek.LastStatementMetrics!.Physical;
            var runes = pattern.EnumerateRunes().Take(3).ToArray();
            if (runes.Length < 3) { return; }
            long first = (await GraphTextIndexTests.RowsAsync(scan, contains, string.Concat(runes))).Count;
            work.ShouldBeLessThanOrEqualTo(first, $"seed={seed}; {statement}; {pattern}");
            if (work < first) { changed++; }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Text seek: Should tell how many trigrams it may count in EXPLAIN (#1840)")]
    public async Task Explain_TextPredicate_ShouldTellTheAnchorRuleAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("text-anchor-explain", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TEXT INDEX t FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);

        // Act / Assert
        foreach (var (pattern, counted) in new[] { ("abc", 1), ("abcdef", 4), ("aaaaaaa", 1), ("😀😀😀x", 2), (GraphTextIndexTests.UniqueAscii(500), 16) })
        {
            var plan = await GraphTextIndexTests.RowsAsync(session, "EXPLAIN " + contains, pattern);
            plan.Single(row => Equals(row[2], "TextIndexSeek"))[5]!.ToString()!
                .ShouldContain($"; anchor=rarest_trigram; counted_trigrams={counted}; recheck=stored_value; access=TextIndexSeek;");
        }
        var scan = await GraphTextIndexTests.RowsAsync(session, "EXPLAIN " + contains, "ab");
        scan.Single(row => Equals(row[2], "LabelScan"))[5]!.ToString()!.ShouldNotContain("anchor=");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Trigram sample: Should hold the first and the last trigram and at most 16 (#1840)")]
    public void Sample_EveryLength_ShouldHoldBothEnds()
    {
        string text = GraphTextIndexTests.UniqueAscii(400);
        for (int length = 3; length <= text.Length; length++)
        {
            // Act
            string pattern = text[..length];
            var sample = GraphTextTrigrams.Sample(pattern);

            // Assert
            var all = GraphTextTrigrams.Keys(pattern, CancellationToken.None).Select(Packed).ToList();
            sample.Length.ShouldBe(Math.Min(16, all.Count));
            sample[0].ShouldBe(GraphTextTrigrams.First(pattern));
            sample[0].ShouldBe(all[0]);
            sample[^1].ShouldBe(all[^1]);
            sample.Select(trigram => all.IndexOf(trigram)).ShouldBeInOrder();
            sample.ShouldBeUnique();
        }
    }

    private static ulong Packed(IndexKey key)
        => BinaryPrimitives.ReadUInt64BigEndian(key.Encoded.Span[1..]);

    private static async Task InsertAsync(GraphDatabaseSession session, int firstKey, string[] values)
    {
        for (int start = 0; start < values.Length; start += 200)
        {
            var rows = values.Skip(start).Take(200).Select((value, i) => (object?)new Dictionary<string, object?> { ["k"] = (long)(firstKey + start + i), ["p"] = value }).ToArray();
            await session.ExecuteAsync("FOR row IN $rows INSERT (:N {k:row.k,p:row.p})", new Dictionary<string, object?> { ["rows"] = rows }, CancellationToken.None);
        }
    }
}
