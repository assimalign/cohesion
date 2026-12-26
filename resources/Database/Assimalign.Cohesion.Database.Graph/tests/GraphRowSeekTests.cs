using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// Covers the exact index seek of MATCH whose value comes from the row that reaches the pattern.
/// </summary>
public sealed class GraphRowSeekTests
{
    private const int count = 400;

    /// <summary>
    /// The seek gives the rows of the scan and reads a small part of the label.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Row seek: a value of the row starts the pattern at the index")]
    [InlineData("UNWIND [3, 5, 5, 900] AS x MATCH (a:N {k: x}) RETURN a.k")]
    [InlineData("UNWIND [3, 5, 5, 900] AS x MATCH (a:N) WHERE a.k = x RETURN a.k")]
    [InlineData("UNWIND [3, 5, 5, 900] AS x MATCH (a:N) WHERE a.g < 9 AND x + 1 = a.k RETURN a.k, x")]
    [InlineData("LET x = 5 MATCH (a:N {k: x}) RETURN a.k")]
    [InlineData("UNWIND $edges AS e MATCH (a:N {k: e.from}) MATCH (b:N {k: e.to}) RETURN a.k, b.k")]
    [InlineData("UNWIND $pairs AS e MATCH (a:N {k: e[0]}), (b:N) WHERE b.k = e[1] RETURN a.k, b.k")]
    [InlineData("UNWIND $edges AS e MATCH (a:N) WHERE a.k = COALESCE(e.none, e.from) RETURN a.k")]
    [InlineData("UNWIND $edges AS e MATCH (a:N) WHERE CASE WHEN e.to > 3 THEN e.to ELSE 0 END = a.k RETURN a.k")]
    [InlineData("MATCH (b:M) MATCH (a:N) WHERE a.k = b.k RETURN a.k, b.k")]
    [InlineData("MATCH (b:M), (a:N {k: b.k}) RETURN a.k, b.k")]
    [InlineData("MATCH (b:M) MATCH (a:N {k: b.k})-[r:R]->(c) RETURN a.k, r.k, c.k")]
    [InlineData("MATCH (b:M) MATCH (c)-[r:R]->(a:N)-[:R]->(d) WHERE b.k = a.k RETURN a.k, r.k, c.k, d.k")]
    [InlineData("MATCH (b:M) OPTIONAL MATCH (a:N {k: b.k + 395}) RETURN a.k, b.k")]
    [InlineData("MATCH (b:M) WHERE EXISTS { MATCH (a:N {k: b.k + 395}) } RETURN b.k")]
    [InlineData("MATCH (b:M) RETURN b.k, [(a:N {k: b.k})-[:R]->(c) | c.k]")]
    [InlineData("MATCH (b:M) CALL (b) { MATCH (a:N {k: b.k}) RETURN a.g AS g } RETURN b.k, g")]
    [InlineData("MATCH (b:M) WITH b.k AS x MATCH (a:N {k: x}) RETURN a.k")]
    [InlineData("MATCH (b:M) MATCH ANY SHORTEST (a:S {k: b.k})-[:R]->{1,3}(c:S) RETURN a.k, c.k")]
    [InlineData("MATCH (b:M) MATCH ALL SHORTEST (a:S {k: b.k})-[:R]->{1,3}(c:S WHERE c.k > a.k) RETURN a.k, c.k")]
    [InlineData("MATCH (b:M) MATCH (a:N {k: b.k}) SET a.g = 7 RETURN a.k, a.g")]
    public async Task Execute_ValueOfTheRow_ShouldSeekAsync(string statement)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("row-seek", new());
        var database = await engine.CreateDatabaseAsync("row-seek");
        await using var session = await database.CreateSessionAsync();
        await FillAsync(session);

        // Act
        var scanned = await TextAsync(session, statement);
        long scan = session.LastStatementMetrics!.Consumed;
        await session.ExecuteAsync("CREATE INDEX by_k FOR (n:N) ON (n.k)");
        await session.ExecuteAsync("CREATE INDEX chain_k FOR (n:S) ON (n.k)");
        var sought = await TextAsync(session, statement);
        long seek = session.LastStatementMetrics!.Consumed;
        var again = await TextAsync(session, statement);
        var plan = await RowsAsync(session, "EXPLAIN " + statement, _parameters);

        // Assert
        scanned.ShouldNotBeEmpty();
        sought.ShouldBe(scanned);
        again.ShouldBe(scanned);
        seek.ShouldBeLessThan(scan / 3);
        plan.Where(row => Equals(row[2], "LabelScan")).ShouldAllBe(row => Equals(row[3], "M"));
        var anchor = plan.First(row => Equals(row[2], "IndexSeek"));
        anchor[4].ShouldBe(Equals(anchor[3], "S") ? "chain_k" : "by_k");
        anchor[6].ShouldBeNull();
    }

    /// <summary>
    /// A value that no index holds gives the rows, or the error, of the statement without an index.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Row seek: a value that an index cannot hold gives what the scan gives")]
    [InlineData("NULL", "k")]
    [InlineData("'5'", "k")]
    [InlineData("TRUE", "k")]
    [InlineData("5.0", "k")]
    [InlineData("5.5", "k")]
    [InlineData("[5]", "k")]
    [InlineData("[NULL]", "k")]
    [InlineData("{a: 5}", "k")]
    [InlineData("point({x: 1, y: 2})", "k")]
    [InlineData("point({x: 1, y: 2})", "p")]
    [InlineData("$vector", "v")]
    [InlineData("$vector", "k")]
    [InlineData("$nan", "k")]
    [InlineData("5 / 0", "k")]
    [InlineData("'x' + 1", "k")]
    [InlineData("m", "k")]
    public async Task Execute_ValueThatNoIndexHolds_ShouldGiveWhatTheScanGivesAsync(string value, string property)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("row-seek", new());
        var database = await engine.CreateDatabaseAsync("row-seek");
        await using var session = await database.CreateSessionAsync();
        await FillAsync(session);
        await session.ExecuteAsync("INSERT (:N {k: NULL, p: point({x: 1, y: 2}), v: $vector}), (:N {k: '5'}), (:N {k: TRUE}), (:N {k: 5.5})", _parameters);
        string[] statements =
        [
            $"MATCH (m:M {{k: 1}}) UNWIND [{value}] AS x MATCH (a:N) WHERE a.{property} = x RETURN a.k",
            $"MATCH (m:M {{k: 1}}) UNWIND [{value}] AS x MATCH (a:N {{{property}: x}}) RETURN a.k",
            $"MATCH (m:M {{k: 1}}) MATCH (a:N {{{property}: {value}}}) RETURN a.k",
            $"MATCH (m:M {{k: 1}}) MATCH (a:Empty) WHERE a.k = {value} RETURN a.k",
        ];

        // Act
        var scanned = await OutcomesAsync(session, statements);
        await session.ExecuteAsync("CREATE INDEX by_k FOR (n:N) ON (n.k)");
        await session.ExecuteAsync("CREATE INDEX empty_k FOR (n:Empty) ON (n.k)");
        var sought = await OutcomesAsync(session, statements);

        // Assert
        sought.ShouldBe(scanned);
    }

    /// <summary>
    /// The counts of the constant, the label and the type decide between them and the seek of the row's value.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Row seek: a constant, a label or a type with fewer entries goes first")]
    [InlineData("MATCH (b:M) MATCH (a:N {k: b.k})-[:R]->(c:N {k: 5}) RETURN a.k", "node=1; property=k; value=5", 1L)]
    [InlineData("MATCH (b:M) MATCH (a:N {k: b.k})-[:R]->(c:N {k: 900}) RETURN a.k", "node=1; property=k; value=900", 2L)]
    [InlineData("MATCH (b:M) MATCH (a:N {k: b.k})-[:R]->(c:N {g: 5}) RETURN a.k", "node=0; property=k; value=b.k", null)]
    [InlineData("MATCH (b:M) MATCH (a:N {g: 5, k: b.k}) RETURN a.k", "node=0; property=k; value=b.k", null)]
    [InlineData("MATCH (b:M) MATCH (a:N {g: b.k}) WHERE a.k = b.k RETURN a.k", "node=0; property=g; value=b.k", null)]
    [InlineData("MATCH (b:M) MATCH (a:N {k: b.k})-[:R]->(c:Five) RETURN a.k", null, null)]
    [InlineData("MATCH (b:M) MATCH (a:N {k: b.k})-[:R]->(c:Five {k: b.k}) RETURN a.k", "node=1; property=k; value=b.k", null)]
    [InlineData("MATCH (b:M) MATCH (a:N {k: b.k})-[:Rare]->(c) RETURN a.k", null, null)]
    [InlineData("MATCH (b:M) MATCH (a:N {k: b.k})-[:R]->(c:N|M) RETURN a.k", "node=0; property=k; value=b.k", null)]
    [InlineData("MATCH (b:M) MATCH (a:N {k: b.k})-[:R]->(b) RETURN a.k", null, null)]
    [InlineData("MATCH (a:N {k: b.k})-[:R]->(b:N) RETURN a.k", null, null)]
    [InlineData("MATCH (a:N)-[:R]->(b:N) WHERE a.k = b RETURN a.k", null, null)]
    public async Task Execute_ConstantBesideTheRow_ShouldChooseByItsCountAsync(string statement, string? detail, long? estimate)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("row-seek", new());
        var database = await engine.CreateDatabaseAsync("row-seek");
        await using var session = await database.CreateSessionAsync();
        await FillAsync(session);
        await session.ExecuteAsync("MATCH (a:N {k: 4}), (b:N {k: 5}) SET b:Five INSERT (a)-[:Rare]->(b)");
        await session.ExecuteAsync("INSERT (:N {k: 900}), (:N {k: 900})");
        var scanned = await TextAsync(session, statement);
        await session.ExecuteAsync("CREATE INDEX by_k FOR (n:N) ON (n.k)");
        await session.ExecuteAsync("CREATE INDEX by_g FOR (n:N) ON (n.g)");
        await session.ExecuteAsync("CREATE INDEX five_k FOR (n:Five) ON (n.k)");

        // Act
        var sought = await TextAsync(session, statement);
        var plan = await RowsAsync(session, "EXPLAIN " + statement);

        // Assert
        sought.ShouldBe(scanned);
        var anchors = plan.Where(row => Equals(row[2], "IndexSeek")).ToArray();
        anchors.Select(row => row[5]).ShouldBe(detail is null ? [] : [detail]);
        if (detail is not null) { anchors[0][6].ShouldBe(estimate); }
    }

    /// <summary>
    /// A value without a seek starts at the next best place, and NULL starts nowhere.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Row seek: a value without a seek reads what the next best start reads")]
    [InlineData("UNWIND [[1], [2]] AS x MATCH (a:N {g: 5}) WHERE a.k = x RETURN a.k", 2 * count / 10)]
    [InlineData("UNWIND [[1], [2]] AS x MATCH (c:Few)-[:R]->(a:N) WHERE a.k = x RETURN a.k", 0)]
    [InlineData("UNWIND [NULL, NULL] AS x MATCH (a:Unset {k: x}) RETURN a.g", 0)]
    public async Task Execute_ValueWithoutSeek_ShouldReadLittleAsync(string statement, int entries)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("row-seek", new());
        var database = await engine.CreateDatabaseAsync("row-seek");
        await using var session = await database.CreateSessionAsync();
        await FillAsync(session);
        await session.ExecuteAsync("UNWIND $rows AS x INSERT (:Unset {g: x, k: NULL})", Rows(0, count));
        await session.ExecuteAsync("INSERT (:Few), (:Few), (:Few), (:Few)");
        await session.ExecuteAsync("CREATE INDEX by_k FOR (n:N) ON (n.k)");
        await session.ExecuteAsync("CREATE INDEX by_g FOR (n:N) ON (n.g)");
        await session.ExecuteAsync("CREATE INDEX unset_k FOR (n:Unset) ON (n.k)");

        // Act
        var rows = await TextAsync(session, statement);
        long work = session.LastStatementMetrics!.Consumed;
        var plan = await RowsAsync(session, "EXPLAIN " + statement);

        // Assert
        rows.ShouldBeEmpty();
        work.ShouldBeInRange(entries, entries + 40);
        plan.ShouldContain(row => Equals(row[2], "IndexSeek"));
    }

    /// <summary>
    /// The WHERE of a selected path holds for the paths that the selection keeps, so it starts no search.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Row seek: the condition behind a path selector does not choose the start")]
    [InlineData("a.k = b.k", "CREATE INDEX by_k FOR (n:T) ON (n.k)")]
    [InlineData("point.distance(a.p, point({x: b.k, y: 0})) < 0.5", "CREATE POINT INDEX by_p FOR (n:T) ON (n.p)")]
    public async Task Execute_ConditionBehindSelector_ShouldStartAtTheLabelAsync(string condition, string index)
    {
        // Arrange
        string statement = $"MATCH (b:M {{k: 5}}) MATCH ANY SHORTEST (a:T)-[:R]->{{1,2}}(c:T) WHERE {condition} RETURN a.k, c.k";
        await using var engine = GraphDatabaseEngine.Create("row-seek", new());
        var database = await engine.CreateDatabaseAsync("row-seek");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:M {k: 5})");
        await session.ExecuteAsync("UNWIND $rows AS x INSERT (:T {k: x, p: point({x: x, y: 0})})", Rows(0, 30));
        await session.ExecuteAsync("MATCH (a:T), (b:T) WHERE b.k = a.k + 1 INSERT (a)-[:R]->(b)");
        var scanned = await TextAsync(session, statement);
        long scan = session.LastStatementMetrics!.Consumed;
        await session.ExecuteAsync(index);

        // Act
        var plan = await RowsAsync(session, "EXPLAIN " + statement);
        var rows = new List<List<string>>();
        var work = new List<long>();
        for (int i = 0; i < 3; i++)
        {
            rows.Add(await TextAsync(session, statement));
            work.Add(session.LastStatementMetrics!.Consumed);
        }

        // Assert
        scanned.ShouldBe(["5|6", "5|7"]);
        rows.ShouldAllBe(row => row.SequenceEqual(scanned));
        work.ShouldAllBe(consumed => consumed == scan);
        plan.ShouldNotContain(row => row[2]!.ToString()!.Contains("Seek"));
    }

    /// <summary>
    /// The planner seeks a value exactly when the index has a key for it.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Row seek: a value is sought exactly when it has an index key")]
    public void IsIndexed_EachKindOfValue_ShouldAgreeWithTheIndexKey()
    {
        // Arrange
        object?[] values =
        [
            null, true, "x", (byte)1, (sbyte)1, (short)1, (ushort)1, 1, 1u, 1L, 1UL, 1m, 1.5, 1.5f,
            double.NaN, double.PositiveInfinity, float.NaN, float.NegativeInfinity, new object?[] { 1L }, DatabaseVector.Create([1f, 2f]),
        ];

        // Act
        var sought = values.Select(GraphRecordCodec.IsIndexed).ToArray();
        var keyed = values.Select(value => Record.Exception(() => { _ = GraphRecordCodec.Key(value); }) is null).ToArray();

        // Assert
        sought.ShouldBe(keyed);
        sought.ShouldBe([.. Enumerable.Repeat(true, 14), .. Enumerable.Repeat(false, 6)]);
    }

    /// <summary>
    /// A kept statement reads the values of each execution, and scans the label after the index is dropped.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Row seek: a repeated statement reads its own values and follows the indexes")]
    public async Task Execute_RepeatedStatement_ShouldReadItsOwnValuesAsync()
    {
        // Arrange
        const string statement = "UNWIND $rows AS x MATCH (a:N {k: x}) RETURN a.k";
        await using var engine = GraphDatabaseEngine.Create("row-seek", new());
        var database = await engine.CreateDatabaseAsync("row-seek");
        await using var session = await database.CreateSessionAsync();
        await FillAsync(session);
        await session.ExecuteAsync("CREATE INDEX by_k FOR (n:N) ON (n.k)");

        // Act
        var first = await TextAsync(session, statement, Rows(5, 2));
        var second = await TextAsync(session, statement, new() { ["rows"] = new object?[] { null, 7L, "7", 7.0, 900L } });
        long seek = session.LastStatementMetrics!.Consumed;
        await session.ExecuteAsync("DROP INDEX by_k");
        var third = await TextAsync(session, statement, Rows(8, 2));
        long scan = session.LastStatementMetrics!.Consumed;

        // Assert
        first.ShouldBe(["5", "6"]);
        second.ShouldBe(["7", "7"]);
        third.ShouldBe(["8", "9"]);
        seek.ShouldBeLessThan(count / 10);
        scan.ShouldBeGreaterThan(count);
    }

    /// <summary>
    /// An operand of a point seek that fails gives an error only when an element is compared.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Row seek: an operand that fails gives what the scan gives, for a point index too")]
    [InlineData("MATCH (m:M {k: 1}) MATCH (a:Empty) WHERE point.distance(a.p, point({x: 1, y: 2})) < 5 / (m.k - 1) RETURN a.k", "")]
    [InlineData("MATCH (m:M {k: 1}) MATCH (a:Place) WHERE point.distance(a.p, point({x: 1, y: 2})) < 5 / (m.k - 1) RETURN a.k", "CG02013")]
    [InlineData("MATCH (m:M {k: 1}) MATCH (a:Place) WHERE point.distance(a.p, point({x: 1, y: 2})) < 5 / m.k RETURN a.k", "1")]
    [InlineData("MATCH (m:M {k: 1}) MATCH (a:Empty) WHERE point.distance(a.p, point({x: 1 / (m.k - 1), y: 2})) < 5 RETURN a.k", "")]
    [InlineData("MATCH (m:M {k: 1}) MATCH (a:Place) WHERE point.distance(a.p, point({x: 1 / (m.k - 1), y: 2})) < 5 RETURN a.k", "CG02013")]
    [InlineData("MATCH (m:M {k: 1}) MATCH (a:Empty) WHERE point.withinBBox(a.p, point({x: 1, y: 1}), point({x: 3 / (m.k - 1), y: 3})) RETURN a.k", "")]
    [InlineData("MATCH (m:M {k: 1}) MATCH (a:Place) WHERE point.withinBBox(a.p, point({x: 1, y: 1}), point({x: 3 / m.k, y: 3})) RETURN a.k", "1")]
    public async Task Execute_FailingOperandOfPointSeek_ShouldGiveWhatTheScanGivesAsync(string statement, string expected)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("row-seek", new());
        var database = await engine.CreateDatabaseAsync("row-seek");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:M {k: 1}), (:Place {k: 1, p: point({x: 2, y: 2})}), (:Place {k: 2, p: point({x: 90, y: 2})})");

        // Act
        var scanned = await OutcomesAsync(session, [statement]);
        await session.ExecuteAsync("CREATE POINT INDEX places FOR (n:Place) ON (n.p)");
        await session.ExecuteAsync("CREATE POINT INDEX empty FOR (n:Empty) ON (n.p)");
        var sought = await OutcomesAsync(session, [statement]);

        // Assert
        scanned.ShouldBe([$"{statement}: {expected}"]);
        sought.ShouldBe(scanned);
    }

    /// <summary>
    /// The seek sees what the statement and its transaction wrote before it.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Row seek: nodes that the statement creates and changes are found")]
    public async Task Execute_NodesOfTheStatement_ShouldBeFoundAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("row-seek", new());
        var database = await engine.CreateDatabaseAsync("row-seek");
        await using var session = await database.CreateSessionAsync();
        await FillAsync(session);
        await session.ExecuteAsync("CREATE INDEX by_k FOR (n:N) ON (n.k)");
        await session.ExecuteAsync("CREATE INDEX new_k FOR (n:New) ON (n.k)");
        await using var transaction = await session.BeginTransactionAsync();

        // Act
        await session.ExecuteAsync("MATCH (a:N {k: 5}) SET a.k = 1005");
        await session.ExecuteAsync("MATCH (a:N {k: 6}) DETACH DELETE a");
        var moved = await TextAsync(session, "UNWIND [5, 6, 7, 1005] AS x MATCH (a:N {k: x}) RETURN x, a.k");
        var created = await TextAsync(session, "UNWIND $rows AS x INSERT (:N {k: x}) WITH x MATCH (a:N {k: x - 1}) RETURN count(*), sum(a.k)", Rows(2_000, 1_000));
        long work = session.LastStatementMetrics!.Consumed;
        var first = await TextAsync(session, "UNWIND $rows AS x INSERT (:New {k: x}) WITH x MATCH (a:New {k: x}) RETURN count(*)", Rows(0, 1_000));
        long firstWork = session.LastStatementMetrics!.Consumed;
        await transaction.RollbackAsync();
        var after = await TextAsync(session, "UNWIND [5, 6, 7, 1005, 2000] AS x MATCH (a:N {k: x}) RETURN x, a.k");

        // Assert
        moved.ShouldBe(["1005|1005", "7|7"]);
        created.ShouldBe([$"999|{Enumerable.Range(2000, 999).Sum(value => (long)value)}"]);
        work.ShouldBeLessThan(20_000);
        first.ShouldBe(["1000"]);
        firstWork.ShouldBeLessThan(20_000);
        after.ShouldBe(["5|5", "6|6", "7|7"]);
    }

    /// <summary>
    /// A list of edges is loaded with one seek for each end.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Row seek: a list of 2000 edges is loaded within the budget")]
    public async Task Execute_LoadOfEdges_ShouldStayWithinTheBudgetAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("row-seek", new());
        var database = await engine.CreateDatabaseAsync("row-seek");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE INDEX by_k FOR (n:P) ON (n.k)");
        await session.ExecuteAsync("UNWIND $rows AS x INSERT (:P {k: x})", Rows(0, 2_000));
        var edges = Enumerable.Range(0, 2_000).Select(index => (object?)new Dictionary<string, object?>
        { ["from"] = (long)index, ["to"] = (long)(index * 7 % 2_000) }).ToArray();

        // Act
        await session.ExecuteAsync("UNWIND $edges AS e MATCH (a:P {k: e.from}) MATCH (b:P {k: e.to}) INSERT (a)-[:R]->(b)",
            new Dictionary<string, object?> { ["edges"] = edges });
        long work = session.LastStatementMetrics!.Consumed;
        var loaded = await TextAsync(session, "MATCH (a:P)-[:R]->(b:P) RETURN count(*), sum(a.k), sum(b.k)");

        // Assert
        loaded.ShouldBe(["2000|1999000|1999000"]);
        work.ShouldBeLessThan(40_000);
    }

    private static readonly Dictionary<string, object?> _parameters = new()
    {
        ["edges"] = new object?[] { Edge(1, 2), Edge(2, 3), Edge(17, 5), Edge(5, 900) },
        ["pairs"] = new object?[] { new object?[] { 1L, 2L }, new object?[] { 17L, 5L }, new object?[] { 5L, 900L } },
        ["vector"] = DatabaseVector.Create([1f, 2f]),
        ["nan"] = double.NaN,
    };

    private static Dictionary<string, object?> Edge(long from, long to)
        => new() { ["from"] = from, ["to"] = to };

    // Nodes N have the keys 0 to 399 and ten groups. Each points to the next one. Five nodes M have the keys 1 to 5.
    // Nodes S have the keys 0 to 399 too, and the first ten are a chain.
    private static async Task FillAsync(GraphDatabaseSession session)
    {
        await session.ExecuteAsync("UNWIND $rows AS x INSERT (:N {k: x, g: x % 10})", Rows(0, count));
        await session.ExecuteAsync("UNWIND $rows AS x INSERT (:M {k: x})", Rows(1, 5));
        await session.ExecuteAsync("UNWIND $rows AS x INSERT (:S {k: x})", Rows(0, count));
        await session.ExecuteAsync("MATCH (a:S), (b:S) WHERE a.k < 9 AND b.k < 10 AND b.k = a.k + 1 INSERT (a)-[:R {k: a.k}]->(b)");
        await session.ExecuteAsync("CREATE INDEX fill FOR (n:N) ON (n.k)");
        for (int start = 0; start < count; start += 40)
        {
            await session.ExecuteAsync("MATCH (a:N), (b:N) WHERE a.k >= $from AND a.k < $to AND b.k = a.k + 1 INSERT (a)-[:R {k: a.k}]->(b)",
                new Dictionary<string, object?> { ["from"] = (long)start, ["to"] = (long)start + 40 });
        }
        await session.ExecuteAsync("DROP INDEX fill");
    }

    private static Dictionary<string, object?> Rows(int start, int length)
        => new() { ["rows"] = Enumerable.Range(start, length).Select(value => (object?)(long)value).ToArray() };

    private static async Task<List<string>> TextAsync(GraphDatabaseSession session, string statement, Dictionary<string, object?>? parameters = null)
        => (await RowsAsync(session, statement, parameters ?? _parameters)).Select(row => string.Join('|', row.Select(Describe))).Order(StringComparer.Ordinal).ToList();

    private static async Task<List<string>> OutcomesAsync(GraphDatabaseSession session, string[] statements)
    {
        var outcomes = new List<string>();
        foreach (string statement in statements)
        {
            try { outcomes.Add(statement + ": " + string.Join(", ", await TextAsync(session, statement))); }
            catch (DatabaseException error) { outcomes.Add(statement + ": " + error.Diagnostics[0].Code); }
        }
        return outcomes;
    }

    private static string Describe(object? value) => value is object?[] list ? "[" + string.Join(',', list.Select(Describe)) + "]"
        : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";
}
