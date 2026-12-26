using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Protocol;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// Covers the operands of a MATCH's WHERE that are tested before the whole pattern is found.
/// </summary>
public sealed class GraphEarlyFilterTests
{
    // Each condition with the variables that it needs. P.n is missing on some nodes, so its conditions can be unknown.
    private static readonly (string Needs, string Text)[] _conditions =
    [
        ("", "1 = 1"),
        ("", "$two = 3"),
        ("", "NULL = 1"),
        ("", "EXISTS { MATCH (z:Q) }"),
        ("a", "a.k < 4"),
        ("a", "a.n > 1"),
        ("a", "a.n IS NULL"),
        ("a", "NOT a:Q"),
        ("a", "(a.k = 1 OR a.g = 0)"),
        ("a", "EXISTS { (a)-[:S]->() }"),
        ("b", "b.k > 2"),
        ("b", "b.n = 1"),
        ("ab", "a.k < b.k"),
        ("ab", "a.n <> b.g"),
        ("ab", "EXISTS { (a)-[:R]->(b) }"),
        ("e", "e.k > 3"),
        ("ae", "e.k = a.k"),
        ("c", "c.k = 1"),
        ("ac", "a.k + c.k > 3"),
        ("bc", "b.k <> c.k"),
        ("p", "length(p) > 1"),
        ("ap", "length(p) > a.g"),
        ("h", "size(h) > 1"),
        ("bh", "size(h) < b.k"),
    ];

    /// <summary>
    /// Every pair of conditions gives the rows of a FILTER behind the MATCH, which tests them after the search.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Early filter: two conditions give the rows of a FILTER after the MATCH")]
    [InlineData("(a:P)", "a")]
    [InlineData("p = (a:P)", "ap")]
    [InlineData("(a:P WHERE a.g < 2)", "a")]
    [InlineData("(a:P), (b:Q)", "ab")]
    [InlineData("(b:Q), (a:P {g: b.g})", "ab")]
    [InlineData("(a:P {g: b.g}), (b:Q)", "ab")]
    [InlineData("(a:P), (b:Q), (c:Q)", "abc")]
    [InlineData("(a:P)-[e:R]->(b)", "abe")]
    [InlineData("(a:P)-[e]-(b)", "abe")]
    [InlineData("(a)<-[e:R]-(b:P)", "abe")]
    [InlineData("p = (a:P)-[e:R]->(b)", "abep")]
    [InlineData("(a)-[e:R]->(b)<-[:R]-(c)", "abce")]
    [InlineData("(a)-[e:R]->(b)-[:R]->(a)", "abe")]
    [InlineData("(a:P)-[e:R]->(b), (b)-[:S]->(c)", "abce")]
    [InlineData("(a:P)-[e:R]->(b), (a)-[:S]->(c)", "abce")]
    [InlineData("(a:P)-[h:R]->{0,3}(b)", "abh")]
    [InlineData("p = (a:P)-[h:R]->{1,3}(b), (c:Q)", "abchp")]
    [InlineData("(a:P)((x)-[h:R]->(y) WHERE x.k < y.k){1,2}(b)", "abh")]
    [InlineData("((a:P)-[e:R]->(b) WHERE a.k < b.k), (c:Q)", "abce")]
    [InlineData("ANY SHORTEST (a:P)-[h:R]->{1,3}(b)", "abh")]
    [InlineData("p = ALL SHORTEST (a:P)-[h:R]->{1,3}(b), (c:Q)", "abchp")]
    [InlineData("TRAIL (a:P)-[h:R]->*(b)", "abh")]
    public async Task Execute_TwoConditions_ShouldGiveTheRowsOfAFilterAsync(string pattern, string variables)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("early-filter", new());
        var database = await engine.CreateDatabaseAsync("early-filter");
        await using var session = await database.CreateSessionAsync();
        await FillAsync(session);
        string[] conditions = _conditions.Where(item => item.Needs.All(variables.Contains)).Select(item => item.Text).ToArray();
        string result = string.Join(", ", variables.Select(name => name switch
        { 'p' => "length(p)", 'h' => "size(h)", _ => $"{name}.k" }));
        var differences = new List<string>();
        int rows = 0;

        // Act
        foreach (string first in conditions)
        {
            foreach (string second in conditions)
            {
                string expected = await TextAsync(session, $"MATCH {pattern} FILTER {first} AND {second} RETURN {result}");
                string actual = await TextAsync(session, $"MATCH {pattern} WHERE {first} AND {second} RETURN {result}");
                rows += actual.Length;
                if (actual != expected) { differences.Add($"{first} AND {second}: {actual} instead of {expected}"); }
            }
        }

        // Assert
        differences.ShouldBeEmpty();
        rows.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// OPTIONAL MATCH, a subquery, a correlated CALL and a repeated MATCH take part as before.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Early filter: every place of a MATCH gives the rows of the undivided WHERE")]
    [InlineData("MATCH (b:Q) OPTIONAL MATCH (a:P) WHERE {b.k = 1 AND a.k > 5} RETURN b.k, a.k")]
    [InlineData("MATCH (b:Q) OPTIONAL MATCH (a:P)-[e:R]->(c) WHERE {b.k = 1 AND e.k > 2 AND c.k <> 4} RETURN b.k, a.k, e.k, c.k")]
    [InlineData("OPTIONAL MATCH (a:P), (b:Q) WHERE {$two = 3 AND a.k = b.k} RETURN a.k, b.k")]
    [InlineData("MATCH (b:P) WHERE EXISTS { MATCH (b)-[:R]->(c), (d:Q) WHERE {b.g = 1 AND c.k > d.k} } RETURN b.k")]
    [InlineData("MATCH p = (b:P)-[:R]->(c) WHERE EXISTS { MATCH p = (x)-[:R]->(y) WHERE {x.g = 1 AND y.k > 2} } RETURN b.k")]
    [InlineData("MATCH (b:P) RETURN b.k, [(b)-[e:R]->(c) WHERE {e.k > 2 AND c.g = 1} | c.k]")]
    [InlineData("MATCH (b:P) CALL (b) { MATCH (b)-[e:R]->(c) WHERE {b.g = 1 AND c.k > 2} RETURN c.k AS k } RETURN b.k, k")]
    [InlineData("MATCH (b:P) MATCH (a:P) WHERE {b.k = 3 AND a.k = 4} RETURN a.k, b.k")]
    [InlineData("MATCH (b:P) OPTIONAL MATCH (b)-[:S]->(c) MATCH (a:P) WHERE {c.k = 1 AND a.k = b.k} RETURN a.k, c.k")]
    [InlineData("MATCH (b:P) OPTIONAL MATCH (b)-[:S]->(c) MATCH (c) WHERE {c.k = 1 AND b.k > 0} RETURN b.k, c.k")]
    [InlineData("MATCH (a:P) WITH COLLECT(a) AS found MATCH (b:P) WHERE {b IN found AND b.k > 5} RETURN b.k, found[0].k")]
    [InlineData("MATCH (a:P), (b:P) WHERE {a.k = 1 AND b.k = 2} RETURN COLLECT(a.k), COLLECT(b.k)")]
    [InlineData("MATCH (a:P), (b:P) WHERE {a.k < 2 AND b.k = 2} SET a.m = b.k RETURN a.k, a.m, b.m")]
    [InlineData("MATCH (a:P) CALL (a) { SET a.m = a.k + 1 RETURN 1 AS one } MATCH (b:P) WHERE {b.m = 3 AND a.k > 1} RETURN a.k, b.k, b.m")]
    [InlineData("MATCH (a:P), (b:Q) WHERE {a.k = 1 AND b.k > 0} CALL (a) { SET a.k = 50 } RETURN b.k")]
    public async Task Execute_Statement_ShouldGiveTheRowsOfTheUndividedWhereAsync(string statement)
    {
        // Arrange: a truth test hides the AND, so its operands stay together.
        string divided = statement.Replace("{ ", "<<").Replace(" }", ">>").Replace("{", "").Replace("}", "").Replace("<<", "{ ").Replace(">>", " }");
        string whole = statement.Replace("{ ", "<<").Replace(" }", ">>").Replace("{", "(").Replace("}", ") IS TRUE").Replace("<<", "{ ").Replace(">>", " }");

        // Act
        string expected = await RunAsync(whole);
        string actual = await RunAsync(divided);

        // Assert
        actual.ShouldBe(expected);
        actual.ShouldNotBeEmpty();

        static async Task<string> RunAsync(string text)
        {
            await using var engine = GraphDatabaseEngine.Create("early-filter", new());
            var database = await engine.CreateDatabaseAsync("early-filter");
            await using var session = await database.CreateSessionAsync();
            await FillAsync(session);
            return await TextAsync(session, text);
        }
    }

    /// <summary>
    /// A condition stops the search where its last variable is bound.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Early filter: a condition stops the search before the rest of the pattern")]
    [InlineData("MATCH (a:P), (b:P) WHERE a.k = 3 RETURN a.k, b.k", 8 + 8)]
    [InlineData("MATCH (a:P), (b:P) WHERE a.k = 3 AND b.k = 4 RETURN a.k, b.k", 8 + 8)]
    [InlineData("MATCH (a:P), (b:P) WHERE b.k = 4 AND NULL = a.k RETURN a.k, b.k", 8)]
    [InlineData("MATCH (a:P), (b:P), (c:P) WHERE a.k = 3 AND b.k = a.k AND c.g = 1 RETURN a.k, b.k", 8 + 8 + 8)]
    [InlineData("MATCH (a:P) WHERE $two = 3 RETURN a.k", 0)]
    [InlineData("MATCH (a:P) MATCH (b:P) WHERE a.k = 3 RETURN b.k", 8 + 8)]
    [InlineData("MATCH (a:P) OPTIONAL MATCH (b:P) WHERE a.k = 3 RETURN b.k", 8 + 8)]
    [InlineData("MATCH (a:P)-[:R]->(b) WHERE a.k = 3 RETURN b.k", 8 + 2)]
    [InlineData("MATCH (a:P)-[e:R]->(b)-[:R]->(c) WHERE e.k = 3 RETURN c.k", 8 + 9 + 2)]
    [InlineData("MATCH (a:P)-[:R]->(b)-[:R]->(c) WHERE b.k = 7 RETURN c.k", 8 + 9 + 1)]
    [InlineData("MATCH (a:P)-[:R]->{1,5}(b) WHERE a.k = 6 RETURN b.k", 8 + 4)]
    [InlineData("MATCH (a:P)-[h:R]->{1,2}(b), (c:P) WHERE size(h) = 2 AND a.k = 6 RETURN b.k", 8 + 2 + 8)]
    [InlineData("MATCH (a:P)-[h:R]->{1,2}(b), (c:P), (d:P) WHERE a.k = 6 AND size(h) + 100 = c.k RETURN d.k", 8 + 2 + 8 + 8)]
    [InlineData("MATCH (a:P), (b:P) WHERE EXISTS { (a)-[:S]->(:Q {k: 1}) } AND b.k = 0 RETURN a.k", null)]
    public async Task Execute_ConditionOfAnEarlyVariable_ShouldReadLessAsync(string statement, int? most)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("early-filter", new());
        var database = await engine.CreateDatabaseAsync("early-filter");
        await using var session = await database.CreateSessionAsync();
        await FillAsync(session);
        string late = statement.Replace("WHERE", statement.Contains("OPTIONAL") ? "WHERE b.k >= 0 AND NOT (1 = 2 OR b.k < 0) AND" : "FILTER");

        // Act
        string expected = await TextAsync(session, late);
        long whole = session.LastStatementMetrics!.Consumed;
        string actual = await TextAsync(session, statement);
        long consumed = session.LastStatementMetrics!.Consumed;

        // Assert
        actual.ShouldBe(expected);
        consumed.ShouldBeLessThanOrEqualTo(most ?? whole / 2);
    }

    /// <summary>
    /// A condition that fails is reported for a row that every other condition accepts, and for no other row.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Early filter: only a row that the other conditions accept reports an error")]
    [InlineData("MATCH (a:P) WHERE 6 / a.k > 2 AND a.k > 0 RETURN a.k", "1; 2")]
    [InlineData("MATCH (a:P) WHERE 6 / a.k >= a.n AND a.k > 0 RETURN a.k", "1; 2")]
    [InlineData("MATCH (a:P) WHERE 6 / a.k > 2 AND a.k < 3 RETURN a.k", "CG02013")]
    [InlineData("MATCH (a:P) WHERE a.k < 3 AND 6 / a.k > 2 RETURN a.k", "CG02013")]
    [InlineData("MATCH (a:P) WHERE a.k > 5 AND a.k RETURN a.k", "CG02013")]
    [InlineData("MATCH (a:P) WHERE a.k AND a.k > 50 RETURN a.k", "")]
    [InlineData("MATCH (a:P), (b:Q) WHERE 6 / a.k = b.k AND a.k > 0 RETURN a.k, b.k", "2|3; 3|2; 4|1; 5|1; 6|1")]
    [InlineData("MATCH (a:P), (b:Q) WHERE 6 / a.k = b.k AND b.k > 50 RETURN a.k, b.k", "")]
    [InlineData("MATCH (a:P), (b:Q) WHERE 6 / a.k = b.k RETURN a.k, b.k", "CG02013")]
    [InlineData("MATCH (a:P)-[e:R]->(b) WHERE 6 / a.k = 2 AND e.k > 0 RETURN a.k, b.k", "3|4")]
    [InlineData("MATCH (a:P) WHERE 1 / 0 = 1 AND a.k > 50 RETURN a.k", "")]
    [InlineData("MATCH (a:P) WHERE 1 / 0 = 1 RETURN a.k", "CG02013")]
    [InlineData("MATCH (a:Nothing) WHERE 1 / 0 = 1 RETURN a.k", "")]
    [InlineData("MATCH (a:P)-[h:R]->{1,2}(b) WHERE size(h) = NULL AND 1 / 0 = 1 RETURN a.k", "")]
    [InlineData("MATCH (a:P)-[h:R]->{1,2}(b) WHERE 1 / 0 = 1 AND size(h) = 5 RETURN a.k", "")]
    [InlineData("MATCH (a:P)-[h:R]->{1,2}(b) WHERE 1 / (size(h) - 2) = 1 AND a.k = 50 RETURN a.k", "")]
    [InlineData("MATCH (a:P)-[h:R]->{1,2}(b) WHERE 1 / (size(h) - 2) = 1 AND a.k = 4 RETURN a.k", "CG02013")]
    [InlineData("MATCH (a:P) WHERE 6 / (a.k * (a.k - 2)) > 0 AND 6 / (a.k - 1) = 3 RETURN a.k", "3")]
    [InlineData("MATCH (a:P) OPTIONAL MATCH (b:Q) WHERE 6 / a.k = b.k AND a.k = 6 RETURN a.k, b.k", "0|; 1|; 2|; 3|; 4|; 5|; 6|1; 7|")]
    public async Task Execute_FailingCondition_ShouldFailForAnAcceptedRowAsync(string statement, string outcome)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("early-filter", new());
        var database = await engine.CreateDatabaseAsync("early-filter");
        await using var session = await database.CreateSessionAsync();
        await FillAsync(session);

        // Act
        string actual;
        try { actual = await TextAsync(session, statement); }
        catch (DatabaseException error) { actual = error.Diagnostics[0].Code; }

        // Assert
        actual.ShouldBe(outcome);
    }

    /// <summary>
    /// A function of the application runs once for a match of the path that its arguments come from.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Early filter: a function of the application is not called more often")]
    [InlineData("MATCH (a:P), (b:P) WHERE is_small(a.k) RETURN a.k, b.k", 8, 24)]
    [InlineData("MATCH (a:P), (b:P) WHERE is_small(a.k) AND a.k = 1 RETURN a.k, b.k", 1, 8)]
    [InlineData("MATCH (a:P) WHERE is_small(a.k) AND a.g = 1 RETURN a.k", 4, 1)]
    [InlineData("MATCH (a:P), (b:P) WHERE is_small(2) RETURN a.k", 8, 64)]
    [InlineData("MATCH (a:P), (b:P) WHERE is_small(b.k) AND a.k = 1 RETURN a.k", 8, 3)]
    public async Task Execute_ApplicationFunction_ShouldBeCalledOncePerPathAsync(string statement, int most, int rows)
    {
        // Arrange
        int calls = 0;
        var builder = GraphDatabaseEngine.CreateBuilder("early-filter");
        builder.Functions.Add(GraphScalarFunction.Create<long, bool>("is_small", value => { calls++; return value < 3; }));
        await using var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("early-filter");
        await using var session = await database.CreateSessionAsync();
        await FillAsync(session);

        // Act
        var result = await RowsAsync(session, statement, _parameters);

        // Assert
        result.Count.ShouldBe(rows);
        calls.ShouldBe(most);
    }

    private static readonly Dictionary<string, object?> _parameters = new() { ["two"] = 2L };

    // Eight nodes P with the keys 0 to 7 in a chain of R, closed by a way back from 7 to 5 and one from 1 to 0. Three
    // nodes Q with the keys 1 to 3. Even nodes P point to Q by S, and every third one has no property n.
    private static async Task FillAsync(GraphDatabaseSession session)
    {
        await session.ExecuteAsync("UNWIND [0, 1, 2, 3, 4, 5, 6, 7] AS x INSERT (:P {k: x, g: x % 2, n: CASE WHEN x % 3 = 0 THEN NULL ELSE x END})");
        await session.ExecuteAsync("UNWIND [1, 2, 3] AS x INSERT (:Q {k: x, g: x % 2})");
        await session.ExecuteAsync("MATCH (a:P), (b:P) FILTER b.k = a.k + 1 INSERT (a)-[:R {k: a.k}]->(b)");
        await session.ExecuteAsync("MATCH (a:P), (b:P) FILTER a.k = 7 AND b.k = 5 OR a.k = 1 AND b.k = 0 INSERT (a)-[:R {k: a.k}]->(b)");
        await session.ExecuteAsync("MATCH (a:P), (b:Q) FILTER a.k = b.k * 2 INSERT (a)-[:S]->(b)");
    }

    private static async Task<string> TextAsync(GraphDatabaseSession session, string statement)
        => string.Join("; ", (await RowsAsync(session, statement, _parameters)).Select(row => string.Join('|', row.Select(Describe))).Order(StringComparer.Ordinal));

    private static string Describe(object? value) => value is object?[] list ? "[" + string.Join(',', list.Select(Describe)) + "]"
        : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";
}
