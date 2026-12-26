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
/// A pattern of one node has its own search. The same pattern followed by an optional hop that no relationship
/// fits goes through the search of a path and has to give the same rows.
/// </summary>
public sealed class GraphNodePatternTests
{
    private const string hop = "-[:Absent]->{0,1}()";

    /// <summary>
    /// Both searches give one result. In a statement, &lt;&gt; stands for the hop.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Node pattern: the search of one node gives the rows of the path search")]
    [InlineData("MATCH (a:P)<> RETURN a.k")]
    [InlineData("MATCH (a)<> RETURN a.k")]
    [InlineData("MATCH (:P)<> RETURN COUNT(*)")]
    [InlineData("MATCH ()<> RETURN COUNT(*)")]
    [InlineData("MATCH (a:P|Q)<> RETURN a.k")]
    [InlineData("MATCH (a:!P)<> RETURN a.k")]
    [InlineData("MATCH (a:P {k: 3})<> RETURN a.k, a.g")]
    [InlineData("MATCH (a:P {k: $two})<> RETURN a.k, a.g")]
    [InlineData("MATCH (a:P {n: NULL})<> RETURN a.k")]
    [InlineData("MATCH (a:P {k: a.g})<> RETURN a.k")]
    [InlineData("MATCH (:P {g: 1})<> RETURN COUNT(*)")]
    [InlineData("MATCH (a:P WHERE a.k > 2 AND a.g = 1)<> RETURN a.k")]
    [InlineData("MATCH (a:P WHERE a.n > 1)<> WHERE a.k < 6 RETURN a.k")]
    [InlineData("MATCH (a:P {g: 1} WHERE a.k > 2)<> RETURN a.k")]
    [InlineData("MATCH ((a:P)<> WHERE a.k > 2) RETURN a.k")]
    [InlineData("MATCH ((a:P)<> WHERE a.k > b.k), (b:Q)<> RETURN a.k, b.k")]
    [InlineData("MATCH (b:Q)<>, ((a:P)<> WHERE a.k > b.k) RETURN a.k, b.k")]
    [InlineData("MATCH (a:P WHERE a.k > b.k)<>, (b:Q)<> RETURN a.k, b.k")]
    [InlineData("MATCH p = (a:P)<> RETURN a.k, length(p), size(nodes(p)), size(relationships(p))")]
    [InlineData("MATCH p = (a:P)<> WHERE length(p) = 0 AND a.k > 3 RETURN a.k")]
    [InlineData("MATCH p = (:P {g: 1})<> RETURN length(p), size(nodes(p))")]
    [InlineData("MATCH p = (a:P WHERE length(p) = 1)<> RETURN a.k")]
    [InlineData("MATCH p = (a:P {k: length(p)})<> RETURN a.k")]
    [InlineData("MATCH p = (a:P)<> RETURN size(COLLECT(p)), size(COLLECT(a)), SUM(a.k)")]
    [InlineData("MATCH (a:P)<> WITH COLLECT(a) AS found RETURN found[0].k, found[3].k, found[-1].k, size(found)")]
    [InlineData("MATCH (a:P)<> RETURN a.k ORDER BY a.g DESC, a.k LIMIT 3")]
    [InlineData("MATCH (a:P)<>, (b:Q)<> RETURN a.k, b.k")]
    [InlineData("MATCH (a:P)<>, (b:P {k: a.g})<> RETURN a.k, b.k")]
    [InlineData("MATCH (a:P {k: b.k})<>, (b:Q)<> RETURN a.k, b.k")]
    [InlineData("MATCH (a:P {k: b.k, g: 1})<>, (b:Q)<> RETURN a.k, b.k")]
    [InlineData("MATCH (a:P)<>, (a:P {g: 1})<> RETURN a.k")]
    [InlineData("MATCH (a:P)<>, (a:Q)<> RETURN COUNT(*)")]
    [InlineData("MATCH (a:P)<>, p = (a)<> RETURN a.k, length(p)")]
    [InlineData("MATCH (a:P)<> MATCH (a {g: 1})<> RETURN a.k")]
    [InlineData("MATCH (a:P)<> MATCH (a WHERE a.k > 5)<> RETURN a.k")]
    [InlineData("MATCH (a:P)<> MATCH (b:Q {k: a.k})<> RETURN a.k, b.k")]
    [InlineData("OPTIONAL MATCH (a:Nothing)<> MATCH (a)<> RETURN COUNT(*)")]
    [InlineData("OPTIONAL MATCH (a:Nothing)<> OPTIONAL MATCH (a:P)<> RETURN a.k")]
    [InlineData("MATCH (b:Q)<> OPTIONAL MATCH (a:P {k: b.k + 6})<> RETURN b.k, a.k")]
    [InlineData("MATCH (b:Q)<> OPTIONAL MATCH p = (a:P {k: b.k + 6})<> RETURN b.k, length(p)")]
    [InlineData("UNWIND [1, NULL, 3] AS x MATCH (a:P {k: x})<> RETURN x, a.k")]
    [InlineData("UNWIND [1, 2] AS a MATCH (a)<> RETURN a")]
    [InlineData("MATCH (b:Q)<> WHERE EXISTS { MATCH (a:P {k: b.k})<> WHERE a.g = 1 } RETURN b.k")]
    [InlineData("MATCH (b:Q)<> CALL (b) { MATCH (a:P)<> WHERE a.k < b.k RETURN COUNT(a) AS less } RETURN b.k, less")]
    [InlineData("MATCH (a:Indexed {k: 4})<> RETURN a.k")]
    [InlineData("MATCH (a:Indexed)<> WHERE a.k > 2 AND a.k < 6 RETURN a.k")]
    [InlineData("MATCH (b:Q)<> MATCH (a:Indexed {k: b.k})<> RETURN a.k, b.k")]
    [InlineData("MATCH (a:Indexed)<> WHERE a.t CONTAINS 'bcd' RETURN a.k")]
    [InlineData("MATCH (a:Placed)<> WHERE point.distance(a.at, point({x: 0, y: 0})) < 3 RETURN a.k")]
    [InlineData("MATCH (a:Placed WHERE point.distance(a.at, point({x: 0, y: 0})) < 3)<> RETURN a.k")]
    [InlineData("MATCH p = (a:Placed)<> WHERE point.distance(a.at, point({x: 0, y: 0})) < 3 RETURN a.k, length(p)")]
    [InlineData("MATCH (a:P)<> WHERE a.k < 3 SET a.m = a.k * 2 RETURN a.k, a.m")]
    [InlineData("MATCH (a:P)<> WHERE a.k < 3 INSERT (:P {k: a.k + 100}) NEXT MATCH (b:P)<> RETURN b.k")]
    [InlineData("MATCH (a:P)<> WHERE a.k > 4 DETACH DELETE a NEXT MATCH (b:P)<> RETURN b.k")]
    [InlineData("MATCH (a:P {k: 1 / 0})<> RETURN a.k")]
    [InlineData("MATCH (a:P WHERE a.k)<> RETURN a.k")]
    [InlineData("MATCH (a:Nothing WHERE a.k)<> RETURN a.k")]
    public async Task Execute_OneNode_ShouldGiveTheRowsOfThePathSearchAsync(string statement)
    {
        // Act
        string expected = await RunAsync(statement.Replace("<>", hop));
        string actual = await RunAsync(statement.Replace("<>", ""));

        // Assert
        actual.ShouldBe(expected);
    }

    /// <summary>
    /// The variables of a match belong to its search, so a row that outlives the match has its own values.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Node pattern: a kept node is not the next one")]
    public async Task Execute_KeptNodes_ShouldBeTheNodesOfTheirRowsAsync()
    {
        // Act
        string nodes = await RunAsync("MATCH (a:P) RETURN a.k AS k, a ORDER BY k");
        string lists = await RunAsync("MATCH p = (a:P) WITH a.k AS k, nodes(p) AS list ORDER BY k RETURN k, list[0].k");

        // Assert
        nodes.ShouldBe("0|0; 1|1; 2|2; 3|3; 4|4; 5|5; 6|6; 7|7");
        lists.ShouldBe("0|0; 1|1; 2|2; 3|3; 4|4; 5|5; 6|6; 7|7");
    }

    /// <summary>
    /// The memory limit of the statement counts the path of the current node.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Node pattern: a path counts as memory of the statement")]
    public async Task Execute_PathOfANode_ShouldBeChargedAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("node-pattern", new());
        var database = await engine.CreateDatabaseAsync("node-pattern");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:P {k: 1})");

        // Act
        await RowsAsync(session, "MATCH (a:P) RETURN COUNT(*)");
        long node = session.LastStatementMetrics!.Memory.PeakRetainedBytes;
        await RowsAsync(session, "MATCH p = (a:P) RETURN COUNT(*)");
        long path = session.LastStatementMetrics!.Memory.PeakRetainedBytes;

        // Assert
        path.ShouldBeGreaterThanOrEqualTo(node + 256);
    }

    private static async Task<string> RunAsync(string statement)
    {
        await using var engine = GraphDatabaseEngine.Create("node-pattern", new());
        var database = await engine.CreateDatabaseAsync("node-pattern");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE INDEX by_k FOR (n:Indexed) ON (n.k)");
        await session.ExecuteAsync("CREATE TEXT INDEX by_t FOR (n:Indexed) ON (n.t)");
        await session.ExecuteAsync("CREATE POINT INDEX by_at FOR (n:Placed) ON (n.at)");
        await session.ExecuteAsync("UNWIND [0, 1, 2, 3, 4, 5, 6, 7] AS x INSERT (:P {k: x, g: x % 2, n: CASE WHEN x % 3 = 0 THEN NULL ELSE x END})");
        await session.ExecuteAsync("UNWIND [1, 2, 3] AS x INSERT (:Q {k: x})");
        await session.ExecuteAsync("UNWIND [0, 1, 2, 3, 4, 5, 6, 7] AS x INSERT (:Indexed {k: x, t: CASE WHEN x % 2 = 0 THEN 'abcde' ELSE 'edcba' END})");
        await session.ExecuteAsync("UNWIND [0, 1, 2, 3, 4, 5, 6, 7] AS x INSERT (:Placed {k: x, at: point({x: x, y: 0})})");
        try
        {
            var rows = await RowsAsync(session, statement, new Dictionary<string, object?> { ["two"] = 2L });
            return string.Join("; ", rows.Select(row => string.Join('|', row.Select(Describe))));
        }
        catch (DatabaseException error) { return error.Diagnostics[0].Code; }
    }

    private static string Describe(object? value) => value switch
    {
        null => "NULL",
        GraphNode node => Describe(node.Properties["k"]),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };
}
