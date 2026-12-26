using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// The statements that the sessions of a database share, so that a repeated text is parsed and planned once.
/// </summary>
public sealed partial class GraphStatementCacheTests
{
    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should parse and plan one shape once and bind every value (#1538)")]
    public async Task ExecuteAsync_RepeatedText_ShouldPlanOnceAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string query = "MATCH (p:Person) WHERE p.k = $value RETURN p.k AS k, $other AS other LIMIT $count";
        int before = fixture.Database.Statements.Count;
        await fixture.RowsAsync(query, Values(("value", 0L), ("other", "x"), ("count", 1L)));
        var kept = fixture.Plan(query);

        // Act
        for (int i = 0; i < 1000; i++)
        {
            string other = "o" + i.ToString(CultureInfo.InvariantCulture);
            var rows = await fixture.RowsAsync(query, Values(("value", (long)(i % 50)), ("other", other), ("count", 1L + i % 3)));
            rows.ShouldBe([(i % 50).ToString(CultureInfo.InvariantCulture) + " " + other]);
        }

        // Assert: a text that is parsed or planned again leaves a new entry.
        fixture.Plan(query).ShouldBeSameAs(kept);
        fixture.Database.Statements.Count.ShouldBe(before + 1);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Statement cache: Should run a kept plan as a new one (#1538)")]
    [InlineData("MATCH (p:Person) WHERE p.k >= $a RETURN p.k AS k ORDER BY k OFFSET $c LIMIT $b")]
    [InlineData("MATCH (p:Person {k: $a}) RETURN p.k, p.g")]
    [InlineData("MATCH (p:Person {k: $a})-[r:KNOWS]->(q:Person) RETURN q.k, r.since")]
    [InlineData("MATCH (p:Person)-[r:KNOWS]->(q:Person {k: $a}) RETURN p.k, r.since")]
    [InlineData("MATCH (p:Person {k: $a})-[r:KNOWS]->{1,3}(q) RETURN q.k ORDER BY q.k")]
    [InlineData("MATCH ANY SHORTEST (p:Person {k: $a})-[r:KNOWS]->+(q:Person {g: $b}) RETURN q.k ORDER BY q.k")]
    [InlineData("MATCH ANY SHORTEST (p:Person {k: $a})-[:KNOWS|SKIPS]->{1,4}(q:Person) RETURN q.k ORDER BY q.k")]
    [InlineData("MATCH ANY SHORTEST (p:Person)-[:KNOWS|SKIPS]->{1,4}(q:Person {k: $a}) RETURN p.k ORDER BY p.k")]
    [InlineData("MATCH (p:Person) WHERE p.k < $a OPTIONAL MATCH (p)-[:KNOWS]->(q {g: $b}) RETURN p.k, q.k ORDER BY p.k LIMIT 7")]
    [InlineData("MATCH (p:Person) WHERE p.k < $a RETURN p.g AS g, COUNT(*) AS n, SUM(p.k + $b) AS s ORDER BY n DESC, g OFFSET $c")]
    [InlineData("MATCH (p:Person) WHERE p.k < $a RETURN p.g + $b AS g, COUNT(*) AS n ORDER BY COUNT(*) % 4, (p.g + $b) * 2 DESC")]
    [InlineData("MATCH (p:Person) WHERE p.k > $a RETURN DISTINCT p.g AS g ORDER BY g LIMIT $b")]
    [InlineData("MATCH (p:Person) WHERE EXISTS { MATCH (p)-[:KNOWS]->(q {g: $b}) WHERE q.k < $a } RETURN p.k ORDER BY p.k")]
    [InlineData("MATCH (p:Person {k: $a}) RETURN p.k, [(p)-[:KNOWS]->(q) WHERE q.g = $b | q.k] AS l")]
    [InlineData("MATCH (p:Person) WHERE p.k < $a CALL (p) { MATCH (p)-[:KNOWS]->(q) WHERE q.g >= $b RETURN COUNT(q) AS n } RETURN p.k, n ORDER BY p.k")]
    [InlineData("MATCH (p:Person) WHERE p.k < $a RETURN p.k AS k UNION ALL MATCH (p:Person) WHERE p.k > $a RETURN p.g AS k ORDER BY k LIMIT $b")]
    [InlineData("MATCH (p:Person {k: $a}) CALL (p) { MATCH (p)-[:KNOWS]->(q) RETURN q.k AS n UNION ALL MATCH (q:Person {k: $c}) RETURN q.k AS n } RETURN p.k, n ORDER BY n")]
    [InlineData("MATCH (p:Person {k: $a}) RETURN p.k AS k UNION ALL MATCH (p:Person {k: $c}) RETURN p.k AS k NEXT RETURN k + $b AS n ORDER BY n")]
    [InlineData("MATCH (p:Person) WHERE p.k < $a RETURN p AS q ORDER BY q.k LIMIT $b NEXT MATCH (q)-[:KNOWS]->(r) RETURN q.k, r.k ORDER BY r.k")]
    [InlineData("MATCH (p:Person) SEARCH p IN (FULLTEXT INDEX words FOR 'red' LIMIT $b) SCORE AS s RETURN p.k ORDER BY p.k")]
    [InlineData("MATCH (p:Person) SEARCH p IN (VECTOR INDEX places FOR [1, $a] LIMIT $b) SCORE AS s RETURN p.k ORDER BY s, p.k")]
    [InlineData("MATCH (p:Person) WHERE p.t CONTAINS 're' AND p.k < $a RETURN reduce(t = 0, i IN [1, $b] | t + i), p.k ORDER BY p.k")]
    [InlineData("LET x = $a FOR y IN [1, 2, 3] RETURN x + y AS z ORDER BY z OFFSET $c")]
    [InlineData("MATCH (p:Person) WHERE p.g = $b AND p.k < $a MATCH (p)-[:KNOWS]->(q:Person {k: $a}) RETURN p.k, q.k")]
    [InlineData("MATCH (p:Person {k: $a}) MATCH (q:Person)-[:KNOWS]->(p) RETURN p.k, q.k")]
    [InlineData("MATCH ANY SHORTEST (p:Person)-[:KNOWS]->{1,3}(q:Person) WHERE p.k = $a RETURN p.k, q.k ORDER BY q.k")]
    [InlineData("FOR i IN [1, 2, 3] MERGE (p:Person {k: i + $c}) RETURN p.k")]
    public async Task ExecuteAsync_KeptPlan_ShouldReturnTheSameRowsAsync(string query)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("MATCH (p:Person), (q:Person) WHERE q.k = p.k + 2 INSERT (p)-[:SKIPS]->(q)");
        await fixture.ExecuteAsync("FOR i IN [1, 2, 3] INSERT (:Other {k: i})");
        await fixture.ExecuteAsync("CREATE INDEX by_k FOR (p:Person) ON (p.k)");
        await fixture.ExecuteAsync("CREATE FULLTEXT INDEX words FOR (p:Person) ON EACH [p.t]");
        await fixture.ExecuteAsync("CREATE TEXT INDEX parts FOR (p:Person) ON (p.t)");
        await fixture.ExecuteAsync("CREATE VECTOR INDEX places FOR (p:Person) ON p.v OPTIONS {dimension: 2, similarity: 'euclidean'}");
        var random = new Random(7);
        bool returned = false;
        GraphStatement? kept = null;

        // Act / Assert
        for (int i = 0; i < 30; i++)
        {
            var values = Values(("a", (long)random.Next(0, 50)), ("b", (long)random.Next(1, 5)), ("c", (long)random.Next(0, 5)));
            var (rows, decoded) = await ReadAsync(() => fixture.RowsAsync(query, values));
            kept ??= fixture.Plan(query);
            // A caller's own tree takes no part in the cache. Both plans start at the same place.
            var expected = await ReadAsync(() => fixture.RowsAsync(GraphQueryRequest.FromGql(query, values)));
            rows.ShouldBe(expected.Rows);
            decoded.ShouldBe(expected.Decoded);
            returned |= rows.Count > 0;
        }
        returned.ShouldBeTrue();
        fixture.Plan(query).ShouldBeSameAs(kept);

        async Task<(List<string> Rows, (long Nodes, long Relationships) Decoded)> ReadAsync(Func<Task<List<string>>> execute)
        {
            var store = fixture.Database.Store;
            var before = (store.NodeRecordsDecoded, store.IncidentRecordsDecoded);
            var rows = await execute();
            return (rows, (store.NodeRecordsDecoded - before.NodeRecordsDecoded, store.IncidentRecordsDecoded - before.IncidentRecordsDecoded));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should report a value that planning refuses as a new planning does (#1538)")]
    public async Task ExecuteAsync_RefusedValue_ShouldReportWhereItIsUsedAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string query = "RETURN $list AS v";
        await fixture.RowsAsync(query, Values(("list", new object?[] { 1L })));
        object? deep = 1L;
        for (int i = 0; i < 200; i++) { deep = new object?[] { deep }; }

        // Act
        var kept = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query, Values(("list", deep))));
        var planned = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(GraphQueryRequest.FromGql(query, Values(("list", deep)))));

        // Assert
        var diagnostic = kept.Diagnostics.ShouldHaveSingleItem();
        var expected = planned.Diagnostics.ShouldHaveSingleItem();
        (diagnostic.Code, diagnostic.Message, diagnostic.Location).ShouldBe((expected.Code, expected.Message, expected.Location));
        fixture.Plan(query);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should keep nothing that belongs to one execution (#1538)")]
    public async Task ExecuteAsync_KeptPlan_ShouldHoldNoValueAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_k FOR (p:Person) ON (p.k)");
        await fixture.ExecuteAsync("CREATE FULLTEXT INDEX words FOR (p:Person) ON EACH [p.t]");
        const string query = "MATCH (p:Person {k: $a}) WHERE EXISTS { MATCH (p)-[:KNOWS]->(q {k: $b}) } RETURN p.g AS g, COUNT(*) AS n " +
            "ORDER BY p.g OFFSET $c LIMIT $b";
        const string search = "MATCH (p:Person) SEARCH p IN (FULLTEXT INDEX words FOR 'red' LIMIT $b) SCORE AS s RETURN p.k";

        // Act
        await fixture.RowsAsync(query, Values(("a", 1L), ("b", 2L), ("c", 0L)));
        await fixture.RowsAsync(search, Values(("b", 2L)));

        // Assert
        var plan = fixture.Plan(query).Plan!.Plan.ShouldNotBeNull();
        plan.Parameters.ShouldBeNull();
        plan.Grouping.ShouldNotBeNull().Scope.ShouldBeNull();
        var page = plan.SortPage.ShouldNotBeNull();
        (page.Offset, page.Limit).ShouldBe((0L, null));
        page.GroupedExpressions.ShouldBeOfType<HashSet<GqlExpression>>().Comparer.ShouldBeSameAs(ReferenceEqualityComparer.Instance);
        var inner = plan.FunctionBindings.ShouldBeOfType<GraphCorrelatedBindings>().Subplans.Values.ShouldHaveSingleItem().Plan;
        inner.Parameters.ShouldBeNull();
        foreach (var path in plan.MatchClauses.Concat(inner.MatchClauses).SelectMany(clause => clause.Paths))
        { path.ShouldBeOfType<GraphSharedPathPlan>().Anchor.ShouldBe(new GraphAnchor(0, null, null, null)); }
        fixture.Plan(search).Plan!.Plan!.MatchClauses[0].ShouldBeOfType<GraphSearchPlan>().Limit.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should choose the access for the values of each execution (#1538)")]
    public async Task ExecuteAsync_OtherValues_ShouldChooseTheAccessAgainAsync()
    {
        // Arrange: each index has one common and one rare value.
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("FOR i IN [1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20] INSERT (:Left&Right {x: 1, y: 2}), (:Left&Right {x: 2, y: 1})");
        await fixture.ExecuteAsync("INSERT (:Left&Right {x: 1, y: 1}), (:Left&Right {x: 3, y: 1}), (:Left&Right {x: 1, y: 3})");
        await fixture.ExecuteAsync("CREATE INDEX by_x FOR (n:Left) ON (n.x)");
        await fixture.ExecuteAsync("CREATE INDEX by_y FOR (n:Right) ON (n.y)");
        const string query = "MATCH (n:Left&Right {x: $x, y: $y}) RETURN n.x, n.y";
        (await ReadAsync(1, 1)).Rows.ShouldBe(["1 1"]);
        var kept = fixture.Plan(query);

        // Act
        var left = await ReadAsync(3, 1);
        var right = await ReadAsync(1, 3);

        // Assert: one index entry leads to the node, whichever index has it.
        left.Rows.ShouldBe(["3 1"]);
        right.Rows.ShouldBe(["1 3"]);
        (left.Decoded, right.Decoded).ShouldBe((1L, 1L));
        fixture.Plan(query).ShouldBeSameAs(kept);

        async Task<(List<string> Rows, long Decoded)> ReadAsync(long x, long y)
        {
            long before = fixture.Database.Store.NodeRecordsDecoded;
            var rows = await fixture.RowsAsync(query, Values(("x", x), ("y", y)));
            return (rows, fixture.Database.Store.NodeRecordsDecoded - before);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Statement cache: Should seek a point index for the values of each execution (#1538)")]
    [InlineData("MATCH (p:Place) WHERE point.distance(p.at, $at) < 0.5 RETURN p.k")]
    [InlineData("LET center = $at MATCH (p:Place) WHERE point.distance(p.at, center) < 0.5 RETURN p.k")]
    public async Task ExecuteAsync_PointIndex_ShouldSeekAgainAsync(string query)
    {
        // Arrange
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ExecuteAsync("FOR i IN $items INSERT (:Place {k: i, at: point({x: i, y: 0})})",
            Values(("items", Enumerable.Range(0, 200).Select(i => (object?)(long)i).ToArray())));
        await fixture.ExecuteAsync("CREATE POINT INDEX places FOR (p:Place) ON (p.at)");
        await ReadAsync(0);
        var kept = fixture.Plan(query);

        // Act
        var near = await ReadAsync(7);
        var far = await ReadAsync(150);

        // Assert: a scan reads 200 nodes.
        near.Rows.ShouldBe(["7"]);
        far.Rows.ShouldBe(["150"]);
        Math.Max(near.Physical, far.Physical).ShouldBeLessThan(50);
        fixture.Plan(query).ShouldBeSameAs(kept);

        async Task<(List<string> Rows, long Physical)> ReadAsync(int x)
        {
            var rows = await fixture.RowsAsync(query, Values(("at", GraphPoint.Create(7203, x, 0))));
            return (rows, fixture.Session.LastStatementMetrics.ShouldNotBeNull().Physical);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Statement cache: Should check OFFSET and LIMIT at every execution (#1538)")]
    [InlineData("MATCH (p:Person) RETURN p.k ORDER BY p.k LIMIT $count", 5_000_000_000L, null)]
    [InlineData("MATCH (p:Person) RETURN p.k ORDER BY p.k OFFSET $count LIMIT 5", 5_000_000_000L, null)]
    [InlineData("MATCH (p:Person {k: 1}) CALL { MATCH (q:Person) RETURN q.k AS k ORDER BY k LIMIT $count } RETURN k", 5_000_000_000L, null)]
    [InlineData("MATCH (p:Person) SEARCH p IN (FULLTEXT INDEX words FOR 'red' LIMIT $count) SCORE AS s RETURN p.k ORDER BY p.k", 5_000_000_000L, "CG02013")]
    [InlineData("MATCH (p:Person) SEARCH p IN (VECTOR INDEX places FOR [1, 2] LIMIT $count) SCORE AS s RETURN p.k ORDER BY p.k", 4097L, "CG02013")]
    public async Task ExecuteAsync_BadCount_ShouldRefuseAsync(string query, long large, string? code)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE FULLTEXT INDEX words FOR (p:Person) ON EACH [p.t]");
        await fixture.ExecuteAsync("CREATE VECTOR INDEX places FOR (p:Person) ON p.v OPTIONS {dimension: 2, similarity: 'euclidean'}");
        var expected = await fixture.RowsAsync(query, Values(("count", 3L)));

        // Act
        string? negative = await CodeAsync(Values(("count", -1L)));
        string? text = await CodeAsync(Values(("count", "x")));
        string? nothing = await CodeAsync(Values(("count", null)));
        string? missing = await CodeAsync(Values());
        string? beyond = await CodeAsync(Values(("count", large)));
        var again = await fixture.RowsAsync(query, Values(("count", 3L)));

        // Assert
        negative.ShouldBe("CG02013");
        text.ShouldBe("CG02013");
        nothing.ShouldBe("CG02013");
        missing.ShouldBe("CG05001");
        beyond.ShouldBe(code);
        expected.ShouldNotBeEmpty();
        again.ShouldBe(expected);

        async Task<string?> CodeAsync(Dictionary<string, object?> values)
        {
            try { await fixture.RowsAsync(query, values); }
            catch (DatabaseException exception) { return exception.Diagnostics.ShouldHaveSingleItem().Code; }
            return null;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should keep a plan for each kind of parameters (#1538)")]
    public async Task ExecuteAsync_OtherKinds_ShouldPlanEachKindOnceAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string query = "FOR x IN $list MATCH (p:Person) WHERE p.k = x RETURN p.k, $value AS v ORDER BY p.k";
        Dictionary<string, object?>[] kinds =
        [
            Values(("list", new object?[] { 1L, 3L }), ("value", 1L)),
            Values(("list", new object?[] { 1L, 3L }), ("value", "a")),
            Values(("list", new object?[] { 1L, 3L }), ("value", null)),
            Values(("list", new object?[] { 1L, null, 3L }), ("value", 1L)),
            Values(("list", new object?[] { 1L, new object?[] { 3L } }), ("value", 1L)),
            Values(("list", new object?[] { 1L, 3L }), ("value", new Dictionary<string, object?> { ["a"] = 1L })),
            Values(("list", new object?[] { 1L, 3L }), ("value", 1L), ("unused", 1L)),
        ];

        // Act / Assert: the order of the parameters and their values are no part of the kind.
        foreach (var kind in kinds)
        {
            var rows = await fixture.RowsAsync(query, kind);
            rows.ShouldBe(await fixture.RowsAsync(GraphQueryRequest.FromGql(query, kind)));
        }
        fixture.Plans(query).Length.ShouldBe(kinds.Length);
        var plans = fixture.Plans(query);
        await fixture.RowsAsync(query, new Dictionary<string, object?> { ["value"] = 5L, ["list"] = new object?[] { 7L, 8L, 9L } });
        await fixture.RowsAsync(query, Values(("list", new object?[] { 4L }), ("value", "other")));
        fixture.Plans(query).ShouldBe(plans, ignoreOrder: true);
        plans.Select(entry => entry.Syntax).Distinct().ShouldHaveSingleItem();
        // The contents of a list that the statement does not read are no part of the kind either.
        await fixture.RowsAsync(query, Values(("list", new object?[] { 4L }), ("value", 1L), ("unused", new object?[] { 1L })));
        await fixture.RowsAsync(query, Values(("list", new object?[] { 4L }), ("value", 1L), ("unused", new object?[] { new object?[] { null } })));
        fixture.Plans(query).Length.ShouldBe(plans.Length + 1);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should count the items of a supplied list in REDUCE (#1538)")]
    public async Task ExecuteAsync_ReduceOverParameter_ShouldPlanEveryTimeAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string query = "RETURN reduce(t = 0, i IN $list | t + i) AS s";
        const string scalar = "RETURN reduce(t = $start, i IN [1, 2] | t + i) AS s";

        // Act
        var small = await fixture.RowsAsync(query, Values(("list", new object?[] { 1L, 2L, 3L })));
        var large = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query, Values(("list", Enumerable.Range(0, 70_000).Select(i => (object?)(long)i).ToArray()))));
        var expected = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(
            GraphQueryRequest.FromGql(query, Values(("list", Enumerable.Range(0, 70_000).Select(i => (object?)(long)i).ToArray())))));
        var again = await fixture.RowsAsync(scalar, Values(("start", 4L)));

        // Assert
        small.ShouldBe(["6"]);
        large.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(expected.Diagnostics[0].Code);
        again.ShouldBe(["7"]);
        fixture.Plans(query).ShouldBeEmpty();
        fixture.Plans(scalar).ShouldHaveSingleItem();
    }

    private static Dictionary<string, object?> Values(params (string Name, object? Value)[] values)
        => values.ToDictionary(pair => pair.Name, pair => pair.Value);

    private static async Task<Fixture> CreateAsync()
    {
        var fixture = await Fixture.CreateAsync();
        await fixture.ExecuteAsync("FOR i IN $items INSERT (:Person {k: i, g: i % 5, t: CASE WHEN i % 7 = 0 THEN 'red' ELSE 'blue' END, v: vector([i, i % 3])})",
            Values(("items", Enumerable.Range(0, 50).Select(i => (object?)(long)i).ToArray())));
        await fixture.ExecuteAsync("MATCH (p:Person), (q:Person) WHERE q.k = p.k + 1 INSERT (p)-[:KNOWS {since: p.k}]->(q)");
        return fixture;
    }

    /// <summary>
    /// One database in memory with one session.
    /// </summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly GraphDatabaseEngine _engine;

        private Fixture(GraphDatabaseEngine engine, GraphDatabase database, GraphDatabaseSession session)
        {
            _engine = engine;
            Database = database;
            Session = session;
        }

        public GraphDatabase Database { get; }

        public GraphDatabaseSession Session { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var engine = GraphDatabaseEngine.Create("statements", new());
            var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
            return new Fixture(engine, database, await database.CreateSessionAsync(CancellationToken.None));
        }

        /// <summary>
        /// Gets the entries of a text that have a plan.
        /// </summary>
        public GraphStatement[] Plans(string text)
            => Database.Statements.Read(text).ToArray().Where(entry => entry.Text == text && entry.Plan is not null).ToArray();

        public GraphStatement Plan(string text) => Plans(text).ShouldHaveSingleItem();

        public async Task<long> ExecuteAsync(string text, Dictionary<string, object?>? parameters = null)
            => (await Session.ExecuteAsync(text, parameters, CancellationToken.None)).AffectedCount;

        /// <summary>
        /// Returns every row as text, its values separated by a space.
        /// </summary>
        public async Task<List<string>> RowsAsync(string text, Dictionary<string, object?>? parameters = null, GraphDatabaseSession? session = null)
            => await RowsAsync(await (session ?? Session).ExecuteAsync(text, parameters, CancellationToken.None));

        public async Task<List<string>> RowsAsync(GraphRequest request) => await RowsAsync(await Session.ExecuteAsync(request, CancellationToken.None));

        private static async Task<List<string>> RowsAsync(DatabaseResult result)
        {
            await using var set = (DatabaseResultSet)result;
            var rows = new List<string>();
            await foreach (var row in set.GetRowsAsync(CancellationToken.None))
            { rows.Add(string.Join(' ', Enumerable.Range(0, row.FieldCount).Select(i => Text(row.GetValue(i))))); }
            return rows;
        }

        private static string Text(object? value) => value switch
        {
            null => "null",
            object?[] list => "[" + string.Join(',', list.Select(Text)) + "]",
            IReadOnlyDictionary<string, object?> map => "{" + string.Join(',', map.Select(pair => pair.Key + ":" + Text(pair.Value))) + "}",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        };

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            await _engine.DisposeAsync();
        }
    }
}
