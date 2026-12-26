using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// Covers the search of a shortest path selector, which every end of one start shares.
/// </summary>
public sealed class GqlSharedShortestSearchTests
{
    private static readonly string[] _selectors = ["ANY SHORTEST", "SHORTEST 1", "SHORTEST 3", "ALL SHORTEST", "SHORTEST 1 GROUPS", "SHORTEST 2 GROUPS"];
    private readonly ITestOutputHelper _output;

    public GqlSharedShortestSearchTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Shared shortest search: rows and bindings equal the search of whole paths")]
    [InlineData("(a:N)-[r:R]->{0,3}(c:N)")]
    [InlineData("(a:N)<-[r:R WHERE r.w > 0]-{1,3}(c:N WHERE c.k <> a.k)")]
    [InlineData("(a:N)-[r:R]->{2,3}(c:N {k: 1})")]
    [InlineData("(a:N)-[r:R]->(m:N)-[s:S]->(c:N)")]
    [InlineData("(a:N)-[r:R]->{0,2}(m:N)-[s]->(c:N)")]
    [InlineData("(a:N)-[r]->(m:N WHERE m.k > 0)-[s:R]->{0,2}(c:N)")]
    [InlineData("(a:N)-[r:R]->{0,2}(m:N WHERE m.k < 2)-[s:R]->{0,2}(c:N)")]
    [InlineData("(a:N)-[r:R]->{1,2}(m:N)-[s:R]->{1,2}(c:N)")]
    [InlineData("(a:N) ((u:N)-[r:R]->(v:N WHERE v.k <> u.k)){0,3} (c:N)")]
    [InlineData("(a:N) ((u:N)-[r:R]->(v:N)-[s]-(w:N)){0,2} (c:N)")]
    [InlineData("(a:N) ((u:N)-[r:R]->(v:N)-[s:S]->(w:N)){1,2} (m:N)-[t:R]->{0,1}(c:N)")]
    [InlineData("(a:N)-[r:R WHERE r.w = a.k]->{1,3}(c:N)")]
    [InlineData("(a:N)-[r:R WHERE r.w <> c.k]->{1,3}(c:N)")]
    [InlineData("(a:N)-[r]-{1,3}(a)")]
    [InlineData("(a:N)-[r:R]->(m:N)-[s:R WHERE s.w >= r.w]->(c:N)")]
    [InlineData("(a:N)-[r:R]->{0,2}(m:N)-[s:R]->{0,2}(m2:N)-[t:S]->{0,1}(c:N)")]
    public async Task MatchAsync_ManyPatterns_ShouldEqualWholePathSearchAsync(string pattern)
    {
        // Arrange: a predicate on the path itself makes the engine judge whole paths, one pair of ends at a time.
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        string[] variables = [.. new[] { "a", "r", "m", "m2", "s", "t", "u", "v", "w", "c" }
            .Where(name => pattern.Contains($"({name}:", StringComparison.Ordinal) || pattern.Contains($"[{name}:", StringComparison.Ordinal) || pattern.Contains($"[{name}]", StringComparison.Ordinal))];
        int rows = 0;
        for (int seed = 0; seed < 4; seed++)
        {
            var database = await engine.CreateDatabaseAsync($"graph{seed}", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await SeedRandomAsync(session, seed, nodes: 5, relationships: 9);
            foreach (string mode in new[] { "WALK", "TRAIL", "SIMPLE", "ACYCLIC" })
            {
                foreach (string selector in _selectors)
                {
                    string selection = selector.EndsWith(" GROUPS", StringComparison.Ordinal) ? $"{selector[..^7]} {mode} GROUPS" : $"{selector} {mode}";
                    string statement = $"MATCH p = {selection} {{0}} RETURN {string.Join(", ", variables)}, p";

                    // Act
                    var whole = await RowsAsync(session, statement.Replace("{0}", $"({pattern} WHERE path_length(p) >= 0)", StringComparison.Ordinal));
                    var shared = await RowsAsync(session, statement.Replace("{0}", pattern, StringComparison.Ordinal));

                    // Assert
                    shared.ShouldBe(whole, $"seed={seed}; {selection} {pattern}");
                    session.LastStatementMetrics!.Memory.RetainedBytes.ShouldBe(0);
                    session.LastStatementMetrics.Memory.ActiveLeases.ShouldBe(0);
                    rows += shared.Count;
                }
            }
        }
        rows.ShouldBeGreaterThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Shared shortest search: the ends of one start share its work")]
    [InlineData("ANY SHORTEST", "(:Start)-[:T]->{1,2}(:End)", 60, 1)]
    [InlineData("ANY SHORTEST", "(:Start)-[:T]->*(:End)", 60, 1)]
    [InlineData("SHORTEST 2", "(:Start)-[:T]->{1,2}(:End)", 60, 2)]
    [InlineData("ALL SHORTEST", "(:Start)-[:T]->(:Middle)-[:T]->(:End)", 60, 4)]
    [InlineData("SHORTEST 1 GROUPS", "(:Start)-[:T]->{0,1}(:Middle)-[:T]->{1,2}(:End)", 60, 4)]
    public async Task MatchAsync_ManyEnds_ShouldSearchOnceAsync(string selector, string pattern, int ends, int each)
    {
        // Arrange: each of four middle nodes leads to every end, and 200 nodes lead nowhere.
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT (:Start), (:Middle), (:Middle), (:Middle), (:Middle)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x INSERT (:End {k: x})", Numbers(ends), CancellationToken.None);
        await session.ExecuteAsync("MATCH (s:Start), (m:Middle) INSERT (s)-[:T]->(m)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("MATCH (m:Middle), (e:End) INSERT (m)-[:T]->(e)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("MATCH (s:Start) UNWIND $xs AS x INSERT (s)-[:T]->(:Aside)", Numbers(200), CancellationToken.None);

        // Act
        var (paths, budget) = await MatchAsync(database, session, $"MATCH p = {selector} {pattern} RETURN p");

        // Assert: 444 relationships, each read once by the search; a search of each pair would read them 60 times.
        paths.Count.ShouldBe(ends * each);
        budget.SelectorPairs.ShouldBeInRange(ends, ends + 205);
        budget.Consumed.ShouldBeLessThan(12_000);
        _output.WriteLine($"{selector} {pattern}: {budget.Consumed} work units");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Shared shortest search: a known end stops the search as soon as its paths are known")]
    [InlineData("ANY SHORTEST", 1, 100)]
    [InlineData("ALL SHORTEST", 2, 600)]
    public async Task ExecuteAsync_KnownEnd_ShouldStopAtTheAnswerAsync(string selector, int paths, int limit)
    {
        // Arrange: both middle nodes lead to the end. The second one, a neighbor of the end and the end lead to 200 more nodes each.
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT (s:Start)-[:T]->(m:First)-[:T]->(e:End), (s)-[:T]->(w:Wide)-[:T]->(e), (m)-[:T]->(h:Wide)",
            cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("MATCH (w:Wide|End) UNWIND $xs AS x INSERT (w)-[:T]->(:Aside)", Numbers(200), CancellationToken.None);

        // Act
        var rows = await RowsAsync(session, $"MATCH (s:Start), (e:End) MATCH p = {selector} (s)-[:T]->+(e) RETURN p");

        // Assert
        _output.WriteLine($"{selector}: {session.LastStatementMetrics!.Physical} work units");
        rows.Count.ShouldBe(paths);
        session.LastStatementMetrics.Physical.ShouldBeLessThan(limit);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Shared shortest search: only the hops of the shortest paths are walked")]
    [InlineData("-[:R]-+", 500)]
    [InlineData("-[:R]-+(m)-[:R]-*", 1_200)]
    [InlineData("-[:R]->*(m)-[:R]->*(n)-[:R]->*", 1_200)]
    public async Task ExecuteAsync_OneShortestPath_ShouldWalkItOnceAsync(string pattern, int limit)
    {
        // Arrange: 16 relationships to the end. Back and forth there are thousands of walks of that length.
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedChainAsync(session, 60);

        // Act
        var rows = await RowsAsync(session, $"MATCH ALL SHORTEST WALK (a:N {{k: 20}}){pattern}(c:N {{k: 36}}) RETURN a.k, c.k");

        // Assert
        _output.WriteLine($"{pattern}: {session.LastStatementMetrics!.Physical} work units");
        rows.ShouldBe(["20|36"]);
        session.LastStatementMetrics.Physical.ShouldBeLessThan(limit);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Shared shortest search: a chain far beyond the pattern costs nothing")]
    [InlineData("MATCH (b:M) MATCH ANY SHORTEST (a:N {k: b.k})-[:R]->{1,3}(c:N) RETURN a.k, c.k", "7|8 7|9 7|10")]
    [InlineData("MATCH (b:M) MATCH ALL SHORTEST (a:N {k: b.k})<-[:R]-{1,2}(c:N) RETURN a.k, c.k", "7|5 7|6")]
    [InlineData("MATCH (a:N {k: 7}), (c:N {k: 8}) MATCH ANY SHORTEST (a)-[:R]->*(c) RETURN a.k, c.k", "7|8")]
    [InlineData("MATCH (a:N {k: 7}), (c:N {k: 8}) MATCH SHORTEST 1 (a)-[:R]->*(m)-[:R]->(c) RETURN a.k, m.k, c.k", "7|7|8")]
    [InlineData("MATCH (a:N {k: 7}) MATCH ANY SHORTEST (a) ((u)-[r:R WHERE r.k < 0]->(v WHERE 6 / (v.k - v.k) < 9))* (c:N) RETURN a.k, c.k", "7|7")]
    [InlineData("MATCH (a:N {k: 7}), (c:N {k: 900}) MATCH ANY SHORTEST (a)-[:R]->*(c WHERE c.k < 0) RETURN a.k, c.k", "")]
    public async Task ExecuteAsync_LongChain_ShouldStopWhereThePatternEndsAsync(string statement, string expected)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedChainAsync(session, 1_500);

        // Act
        var rows = await RowsAsync(session, statement);

        // Assert
        string.Join(' ', rows).ShouldBe(expected);
        session.LastStatementMetrics!.Physical.ShouldBeLessThan(200);
        _output.WriteLine($"{session.LastStatementMetrics.Physical} work units");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Shared shortest search: lengths that the pattern cannot have are not walked")]
    [InlineData(" ((x)-[:R]->(y)-[:R]->(z)){16,} ", "0|0")]
    [InlineData(" ((x)-[:R]->(y)-[:R]->(z)){16,} (m)-[:R]->", "0|1")]
    [InlineData("-[:R]->+(m WHERE m.k > c.k)-[:R]->+", "0|0")]
    [InlineData("-[:R]->+(m WHERE m.k < 0)-[:R]->+", "")]
    [InlineData("-[:R]->+(m WHERE m.k < 0 - c.k)-[:R]->+", "")]
    public async Task ExecuteAsync_ManyWalks_ShouldSkipImpossibleLengthsAsync(string pattern, string expected)
    {
        // Arrange: two nodes with two relationships each way, so that a length of n has 2^n walks.
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT (a:N {k: 0})-[:R]->(b:N {k: 1})-[:R]->(a), (a)-[:R]->(b), (b)-[:R]->(a)", cancellationToken: CancellationToken.None);

        // Act
        var rows = await RowsAsync(session, $"MATCH ANY SHORTEST WALK (a:N {{k: 0}}){pattern}(c:N) RETURN a.k, c.k");

        // Assert
        string.Join(' ', rows).ShouldBe(expected);
        session.LastStatementMetrics!.Physical.ShouldBeLessThan(1_000);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Shared shortest search: walks that cannot reach the end in time are not followed")]
    [InlineData("SHORTEST 2 WALK", "-[:R]->+")]
    [InlineData("SHORTEST 2 GROUPS", "-[:R]->+(m)-[:R]->*")]
    public async Task ExecuteAsync_LengthsBetween_ShouldNotWalkAsync(string selector, string pattern)
    {
        // Arrange: one relationship to the end, or 20 steps with two relationships each, so nothing between 1 and 20.
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x INSERT (:N {k: x})", Numbers(21), CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x MATCH (a:N {k: x}), (b:N {k: x + 1}) INSERT (a)-[:R]->(b), (a)-[:R]->(b)", Numbers(20), CancellationToken.None);
        await session.ExecuteAsync("MATCH (a:N {k: 0}), (b:N {k: 20}) INSERT (a)-[:R]->(b)", cancellationToken: CancellationToken.None);
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            $"MATCH p = {selector} (a:N {{k: 0}}){pattern}(c:N {{k: 20}}) RETURN path_length(p) LIMIT 2", cancellationToken: CancellationToken.None);

        // Act
        var lengths = new List<string>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            lengths.Add(Text(row.GetValue(0)));
        }

        // Assert
        lengths.ShouldBe(["1", "20"]);
        session.LastStatementMetrics!.Physical.ShouldBeLessThan(5_000);
        _output.WriteLine($"{session.LastStatementMetrics.Physical} work units");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Shared shortest search: walks are not followed once the mode has no longer path")]
    public async Task ExecuteAsync_ModeEndsEarly_ShouldNotFollowWalksAsync()
    {
        // Arrange: a star, where a walk goes on for ever and no path without a repeated node is longer than 2.
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x INSERT (:N {k: x})", Numbers(100), CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x MATCH (a:N {k: 0}), (b:N {k: x + 1}) INSERT (a)-[:R]->(b)", Numbers(99), CancellationToken.None);

        // Act
        var rows = await RowsAsync(session, "MATCH SHORTEST 2 ACYCLIC (a:N {k: 1})-[:R]-+(c:N {k: 2}) RETURN a.k, c.k");

        // Assert
        rows.ShouldBe(["1|2"]);
        session.LastStatementMetrics!.Physical.ShouldBeLessThan(5_000);
        _output.WriteLine($"{session.LastStatementMetrics.Physical} work units");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Shared shortest search: a node that no path can start from or end at is not searched")]
    public async Task MatchAsync_RefusedEnds_ShouldNotSearchAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedChainAsync(session, 200);

        // Act
        var refused = await MatchAsync(database, session, "MATCH p = ANY SHORTEST (a:N WHERE a.k = 5)-[:R]->{1,3}(c:N) RETURN p");
        var none = await MatchAsync(database, session, "MATCH p = ANY SHORTEST (a:N WHERE a.k < 0)-[:R]->{1,3}(c:N) RETURN p");
        var self = await MatchAsync(database, session, "MATCH p = ANY SHORTEST (a:N)-[:R]->{1,3}(a:N {k: 0 - 1}) RETURN p");

        // Assert
        refused.Paths.Count.ShouldBe(3);
        refused.Budget.SelectorStates.ShouldBeLessThan(60);
        none.Paths.ShouldBeEmpty();
        none.Budget.SelectorStates.ShouldBe(0);
        self.Paths.ShouldBeEmpty();
        self.Budget.SelectorStates.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Shared shortest search: a pair without a path ends where the mode ends")]
    [InlineData("ALL SHORTEST ACYCLIC", "(a:N)-[]-(m:N)-[]->+(c:N)")]
    [InlineData("SHORTEST 2 SIMPLE GROUPS", "(a:N)-[]-*(m:N)-[:S]->(c:N)")]
    [InlineData("SHORTEST 9 TRAIL", "(a:N)-[:R]->+(c:N)")]
    [InlineData("ANY SHORTEST ACYCLIC", "(a:N) ((u:N)-[]-(v:N)-[]->(w:N))+ (c:N)")]
    public async Task ExecuteAsync_RepetitionForbidden_ShouldEndWithTheModeAsync(string selector, string pattern)
    {
        // Arrange: a walk can go on for ever in this graph, a path of the mode cannot.
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedRandomAsync(session, seed: 3, nodes: 6, relationships: 14);

        // Act
        var whole = await RowsAsync(session, $"MATCH p = {selector} ({pattern} WHERE path_length(p) >= 0) RETURN a, c, p");
        long pairs = session.LastStatementMetrics!.Physical;
        var shared = await RowsAsync(session, $"MATCH p = {selector} {pattern} RETURN a, c, p");

        // Assert
        shared.ShouldBe(whole);
        shared.ShouldNotBeEmpty();
        session.LastStatementMetrics!.Physical.ShouldBeLessThan(pairs);
        _output.WriteLine($"{selector} {pattern}: {session.LastStatementMetrics.Physical} work units, {pairs} for whole paths");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Shared shortest search: the limit of 64 relationships fails only when a longer path exists")]
    [InlineData("SHORTEST 32 WALK", "(a:C {k: 0})-[:R]->+(c:C {k: 1})", "32")]
    [InlineData("SHORTEST 33 WALK", "(a:C {k: 0})-[:R]->+(c:C {k: 1})", "CG05004")]
    [InlineData("SHORTEST 33 WALK", "(a:C {k: 0})-[:R]->+(c:C {k: 0})", "CG05004")]
    [InlineData("SHORTEST 33 WALK", "(a:C {k: 0})-[:R]->+(m)-[:R]->(c:C {k: 0})", "CG05004")]
    [InlineData("SHORTEST 33 WALK", "(a:C {k: 0})-[:R]->{1,64}(c:C {k: 1})", "32")]
    [InlineData("SHORTEST 33 ACYCLIC", "(a:C {k: 0})-[:R]->+(c:C {k: 1})", "1")]
    [InlineData("ANY SHORTEST", "(a:L {k: 0})-[:R]->+(c:L {k: 70})", "1")]
    [InlineData("SHORTEST 2", "(a:L {k: 0})-[:R]->+(c:L {k: 70})", "CG05004")]
    [InlineData("SHORTEST 2 GROUPS", "(a:L {k: 0})-[:R]->+(m)-[:R]->*(c:L {k: 70})", "CG05004")]
    [InlineData("SHORTEST 2", "(a:L {k: 0})-[:R]->+(c:L {k: 64})", "1")]
    [InlineData("SHORTEST 2", "(a:L {k: 0})-[:R]->+(m)-[:R]->(c:L {k: 64})", "1")]
    [InlineData("ANY SHORTEST WALK", "(a:O {k: 0}) ((x)-[:R]->(y)-[:R]->(z))+ (c:O {k: 33})", "CG05004")]
    [InlineData("ANY SHORTEST TRAIL", "(a:O {k: 0}) ((x)-[:R]->(y)-[:R]->(z))+ (c:O {k: 33})", "0")]
    [InlineData("SHORTEST 2 ACYCLIC", "(a:O {k: 0}) ((x)-[:R]->(y)-[:R]->(z))+ (c:O {k: 33})", "0")]
    [InlineData("SHORTEST 2 ACYCLIC", "(a:P {k: 0})-[:R]->+(c:P {k: 11})", "1")]
    [InlineData("SHORTEST 2 TRAIL", "(a:P {k: 0})-[:R]->+(c:P {k: 11})", "2")]
    [InlineData("SHORTEST 3 TRAIL", "(a:P {k: 0})-[:R]->+(c:P {k: 11})", "CG05004")]
    [InlineData("SHORTEST 4 SIMPLE", "(a:Q {k: 0})-[:R]->+(c:Q {k: 0})", "3")]
    [InlineData("SHORTEST 4 TRAIL", "(a:Q {k: 0})-[:R]->+(c:Q {k: 0})", "CG05004")]
    public async Task ExecuteAsync_CountNotReached_ShouldFailOnlyWhenPathsGoOnAsync(string selector, string pattern, string expected)
    {
        // Arrange: a cycle of two nodes, a chain of 70 relationships whose first node also leads to its last one, and
        // a cycle of 35 nodes, in which an even number of relationships leads from node 0 to node 33 on the second round.
        // The fourth one is a chain of 11 relationships with a cycle of 55 at node 5 and a cycle of 3 at node 7. The
        // last one is three cycles of 35 that share node 0.
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT (a:C {k: 0})-[:R]->(:C {k: 1})-[:R]->(a)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x INSERT (:L {k: x})", Numbers(71), CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x MATCH (a:L {k: x}), (b:L {k: x + 1}) INSERT (a)-[:R]->(b)", Numbers(70), CancellationToken.None);
        await session.ExecuteAsync("MATCH (a:L {k: 0}), (b:L {k: 70}) INSERT (a)-[:R]->(b)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x INSERT (:O {k: x})", Numbers(35), CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x MATCH (a:O {k: x}), (b:O {k: (x + 1) % 35}) INSERT (a)-[:R]->(b)", Numbers(35), CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x INSERT (:P {k: x})", Numbers(68), CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x MATCH (a:P {k: x}), (b:P {k: x + 1}) WHERE NOT x IN [11, 65] INSERT (a)-[:R]->(b)", Numbers(67), CancellationToken.None);
        await session.ExecuteAsync("MATCH (a:P {k: 5}), (b:P {k: 12}), (c:P {k: 65}), (d:P {k: 7}), (e:P {k: 66}), (f:P {k: 67}) " +
            "INSERT (a)-[:R]->(b), (c)-[:R]->(a), (d)-[:R]->(e), (f)-[:R]->(d)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x INSERT (:Q {k: x})", Numbers(103), CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x MATCH (a:Q {k: x}), (b:Q {k: x + 1}) WHERE x % 34 > 0 INSERT (a)-[:R]->(b)", Numbers(102), CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x MATCH (a:Q {k: 0}), (b:Q {k: 34 * x + 1}), (c:Q {k: 34 * x + 34}) INSERT (a)-[:R]->(b), (c)-[:R]->(a)",
            Numbers(3), CancellationToken.None);

        // Act
        string actual;
        try
        {
            actual = Text((await RowsAsync(session, $"MATCH {selector} {pattern} RETURN a.k, c.k")).Count);
        }
        catch (DatabaseException error)
        {
            actual = error.Diagnostics[0].Code;
        }

        // Assert
        actual.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Shared shortest search: an expression fails only on a hop that a path takes")]
    [InlineData("(a:N {k: 5})-[r:R WHERE 6 / (r.k - 9) < 0]->{1,3}(c:N {k: 7})", "5|7")]
    [InlineData("(a:N {k: 5})-[r:R WHERE 6 / (r.k - 6) < 9]->{1,3}(c:N {k: 7})", "CG02013")]
    [InlineData("(a:N {k: 5})-[r:R]->{1,2}(m:N WHERE 6 / (m.k - 9) < 0)-[:R]->(c:N {k: 7})", "5|7")]
    [InlineData("(a:N {k: 5})-[r:R]->{1,2}(m:N WHERE 6 / (m.k - 6) < 9)-[:R]->(c:N {k: 7})", "CG02013")]
    [InlineData("(a:N {k: 5})-[r:R]->{1,2}(m:N WHERE 6 / (m.k - 6) < 9)-[:R]->{0,1}(c:N {k: 7})", "CG02013")]
    [InlineData("(a:N {k: 5}) ((u)-[r:R WHERE 6 / (r.k - 5) < 9]->(v:M)){1,2} (c)", "")]
    [InlineData("(a:N {k: 5})-[r:R WHERE 6 / (r.k - 99) < 9]->{2,}(c:N {k: 8})", "5|8")]
    [InlineData("(a:N {k: 5})-[r:R WHERE 6 / (r.k - 99) < 9]->{1,}(c:N {k: 8})", "CG02013")]
    public async Task ExecuteAsync_FailingExpression_ShouldFailOnlyOnThePathAsync(string pattern, string expected)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("shared", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedChainAsync(session, 20);
        await session.ExecuteAsync("MATCH (a:N {k: 5}), (b:N {k: 8}) INSERT (a)-[:R {k: 99}]->(b)", cancellationToken: CancellationToken.None);

        // Act
        string actual;
        try
        {
            actual = string.Join(' ', await RowsAsync(session, $"MATCH ANY SHORTEST {pattern} RETURN a.k, c.k"));
        }
        catch (DatabaseException error)
        {
            actual = error.Diagnostics[0].Code;
        }

        // Assert
        actual.ShouldBe(expected);
    }

    private static async Task SeedRandomAsync(GraphDatabaseSession session, int seed, int nodes, int relationships)
    {
        var random = new Random(seed);
        await session.ExecuteAsync("INSERT " + string.Join(", ", Enumerable.Range(0, nodes).Select(id => $"(:N {{id: {id}, k: {random.Next(3)}}})")),
            cancellationToken: CancellationToken.None);
        for (int i = 0; i < relationships; i++)
        {
            await session.ExecuteAsync($"MATCH (a:N {{id: {random.Next(nodes)}}}), (b:N {{id: {random.Next(nodes)}}}) " +
                $"INSERT (a)-[:{(random.Next(3) == 0 ? "S" : "R")} {{w: {random.Next(3)}}}]->(b)", cancellationToken: CancellationToken.None);
        }
    }

    // One chain of nodes with k = 0, 1, …, and a node of another label that holds 7.
    private static async Task SeedChainAsync(GraphDatabaseSession session, int nodes)
    {
        await session.ExecuteAsync("CREATE INDEX byKey FOR (n:N) ON (n.k)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x INSERT (:N {k: x})", Numbers(nodes), CancellationToken.None);
        await session.ExecuteAsync("UNWIND $xs AS x MATCH (a:N {k: x}) MATCH (b:N {k: x + 1}) INSERT (a)-[:R {k: x}]->(b)", Numbers(nodes - 1), CancellationToken.None);
        await session.ExecuteAsync("INSERT (:M {k: 7})", cancellationToken: CancellationToken.None);
    }

    private static Dictionary<string, object?> Numbers(int count)
    {
        return new Dictionary<string, object?> { ["xs"] = Enumerable.Range(0, count).ToArray() };
    }

    private static async Task<List<string>> RowsAsync(GraphDatabaseSession session, string statement)
    {
        var rows = new List<string>();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(index => Text(row.GetValue(index)))));
        }
        return rows;
    }

    private static string Text(object? value) => value switch
    {
        GraphPath path => $"path {string.Join(',', path.Nodes.Select(node => node.Id.Value))} {string.Join(',', path.Relationships.Select(edge => edge.Id.Value))}",
        GraphNode node => $"node {node.Id.Value}",
        GraphRelationship edge => $"relationship {edge.Id.Value}",
        string text => text,
        IEnumerable list => $"[{string.Join(", ", list.Cast<object?>().Select(Text))}]",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
    };

    private static async Task<(List<GraphPath> Paths, GraphPlanExecutor.ExpansionBudget Budget)> MatchAsync(GraphDatabase database,
        GraphDatabaseSession session, string source)
    {
        var budget = new GraphPlanExecutor.ExpansionBudget();
        var paths = await database.RunAsync(session, async operation =>
        {
            var plan = new GraphPlanner(database, operation.Context.Snapshot).Plan(GraphPathsQueryRequest.FromGql(source).Statement.GqlExpression, paths: true);
            var output = new List<Dictionary<string, object?>>();
            await GraphPlanExecutor.MatchAsync(database, operation, plan.MatchClauses[0].Paths[0], new(StringComparer.Ordinal), output,
                budget, null, CancellationToken.None);
            return output.Select(row => (GraphPath)row["p"]!).ToList();
        }, CancellationToken.None);
        budget.Memory.RetainedBytes.ShouldBe(0);
        budget.Memory.ActiveLeases.ShouldBe(0);
        return (paths, budget);
    }
}
