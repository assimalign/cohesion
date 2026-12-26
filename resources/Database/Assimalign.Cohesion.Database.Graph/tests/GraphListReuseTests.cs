using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphListReuseTests
{
    private const int length = 1_000;

    [Theory(DisplayName = "Cohesion Test [Graph] - List reuse: Should read a list that every row carries a fixed number of times")]
    [InlineData("FOR k IN $ks LET ys = $m.items RETURN count(ys)", 300L)]
    [InlineData("FOR k IN $ks LET ys = $m['items'] RETURN count(ys)", 300L)]
    [InlineData("FOR k IN $ks LET ys = $m.inner.items RETURN count(ys)", 300L)]
    [InlineData("FOR k IN $ks LET ys = $rows[1] RETURN count(ys)", 300L)]
    [InlineData("FOR k IN $ks LET ys = $rows[$i] RETURN count(ys)", 300L)]
    [InlineData("FOR k IN $ks LET ys = $rows[1], zs = $rows[0] RETURN count(ys[k] + zs[k])", 300L)]
    [InlineData("FOR k IN $ks LET y = [$xs] RETURN count(y)", 300L)]
    [InlineData("FOR k IN $ks LET y = [[$xs, k], $m.items] RETURN count(y)", 300L)]
    [InlineData("FOR k IN $ks LET y = {items: $xs, k: k} RETURN count(y)", 300L)]
    [InlineData("LET xs = $xs FOR k IN $ks LET y = {items: xs, more: [xs, xs]} RETURN count(y)", 300L)]
    [InlineData("FOR k IN $ks RETURN DISTINCT $xs AS xs NEXT RETURN count(xs)", 1L)]
    [InlineData("FOR k IN $ks WITH DISTINCT $m.items AS ys, k % 3 AS g RETURN count(ys)", 3L)]
    [InlineData("FOR k IN $ks WITH DISTINCT [$xs, k % 3] AS y RETURN count(y)", 3L)]
    [InlineData("FOR k IN $ks LET xs = $xs RETURN xs, count(*) AS c GROUP BY xs NEXT RETURN c", 300L)]
    [InlineData("FOR k IN $ks LET y = {items: $m.items, g: k % 3} RETURN y, count(*) AS c GROUP BY y NEXT RETURN count(c)", 3L)]
    [InlineData("FOR k IN $ks RETURN count(DISTINCT $xs)", 1L)]
    [InlineData("FOR k IN $ks RETURN size(collect(DISTINCT $rows[1]))", 1L)]
    [InlineData("CALL { FOR k IN $ks RETURN $xs AS xs UNION FOR k IN $ks RETURN $xs AS xs } RETURN count(xs)", 1L)]
    [InlineData("CALL { FOR k IN $ks RETURN $xs AS xs UNION FOR k IN $ks RETURN $xs AS xs EXCEPT RETURN [1] AS xs } RETURN count(xs)", 1L)]
    [InlineData("CALL { FOR k IN $ks RETURN $xs AS xs EXCEPT ALL RETURN $xs AS xs } RETURN count(xs)", 299L)]
    [InlineData("CALL { FOR k IN $ks RETURN $xs AS xs INTERSECT ALL FOR k IN $ks RETURN $xs AS xs } RETURN count(xs)", 300L)]
    [InlineData("FOR k IN $ks INSERT (:P {k: k, n: size($m.items)})", 300L)]
    [InlineData("FOR k IN $ks LET ys = $m.items INSERT (:P {k: k, n: size(ys)})", 300L)]
    [InlineData("LET ys = $m.items FOR k IN $ks CALL (ys, k) { RETURN [ys, k] AS y } RETURN count(y)", 300L)]
    public async Task Execute_ListInEveryRow_ShouldBoundListVisitsAsync(string statement, long expected)
    {
        // Arrange: 300 rows and lists of 1,000 numbers, so one read of a list for each row is 300,000 visits.
        await using var engine = GraphDatabaseEngine.Create("list-reuse", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var (visits, rows) = await CountVisitsAsync(session, statement);

        // Assert
        rows.ShouldBe(new object?[] { expected });
        visits.ShouldBeInRange(length, 24 * length);
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - List reuse: Should return one list from every row without measuring it again")]
    [InlineData("FOR k IN $ks RETURN $xs AS xs", 300)]
    [InlineData("FOR k IN $ks RETURN [$m.items, k] AS y", 300)]
    [InlineData("FOR k IN $ks RETURN $xs AS xs ORDER BY k DESC", 300)]
    [InlineData("FOR k IN $ks RETURN $xs AS xs UNION ALL RETURN $m.items AS xs", 301)]
    [InlineData("FOR k IN $ks RETURN DISTINCT $xs AS xs", 1)]
    [InlineData("FOR k IN $ks RETURN DISTINCT [$m.items, k % 3] AS y", 3)]
    public async Task Execute_ListInEveryResultRow_ShouldMeasureItOnceAsync(string statement, int expected)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-reuse-rows", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var (visits, rows) = await CountVisitsAsync(session, statement);

        // Assert
        rows.Count.ShouldBe(expected);
        visits.ShouldBeInRange(length, 24 * length);
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - List reuse: Should let go of a part of a parameter that only one row names")]
    public async Task Execute_PartNamedByARow_ShouldHoldOnePartAtATimeAsync()
    {
        // Arrange: the 60 lists together take more than 2 MiB.
        await using var engine = GraphDatabaseEngine.Create("list-reuse-part", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var parameters = new Dictionary<string, object?>
        {
            ["ks"] = Enumerable.Range(0, 60).ToArray(),
            ["rows"] = Enumerable.Range(0, 60).Select(k => (object?)Enumerable.Range(k, length).ToArray()).ToArray(),
        };
        var request = GraphQueryRequest.FromGql("FOR k IN $ks LET ys = $rows[k] RETURN sum(ys[0])", parameters, new() { MemoryBytes = 512 * 1024 });

        // Act
        var rows = await ReadAsync((DatabaseResultSet)await session.ExecuteAsync(request, CancellationToken.None));

        // Assert
        rows.ShouldBe(new object?[] { 60L * 59 / 2 });
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - List reuse: Should treat equal lists of different types and rows as one value")]
    [InlineData("FOR k IN $ks RETURN DISTINCT CASE k % 3 WHEN 0 THEN $a WHEN 1 THEN $b ELSE $c END AS v NEXT RETURN count(v)", 1L)]
    [InlineData("FOR k IN $ks LET v = CASE k % 4 WHEN 0 THEN $a WHEN 1 THEN $b WHEN 2 THEN [x IN $c | x] ELSE $d END RETURN DISTINCT v NEXT RETURN count(v)", 2L)]
    [InlineData("FOR k IN $ks LET v = CASE k % 4 WHEN 0 THEN $a WHEN 1 THEN $b WHEN 2 THEN $c ELSE $d END RETURN v, count(*) AS c GROUP BY v NEXT RETURN max(c)", 225L)]
    [InlineData("FOR k IN $ks RETURN count(DISTINCT CASE k % 4 WHEN 0 THEN [$a, 1] WHEN 1 THEN [$b, 1.0] WHEN 2 THEN [$c, 2] ELSE [$d, 1] END)", 3L)]
    [InlineData("FOR k IN $ks RETURN count(DISTINCT CASE k % 3 WHEN 0 THEN {x: $a, y: 1} WHEN 1 THEN {y: 1, x: $b} ELSE {x: $b} END)", 2L)]
    public async Task Execute_EqualLists_ShouldGroupTogetherAsync(string statement, long expected)
    {
        // Arrange: $a, $b and $c hold the same numbers as different types, and $d differs in its last value.
        await using var engine = GraphDatabaseEngine.Create("list-reuse-equal", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var (_, rows) = await CountVisitsAsync(session, statement);

        // Assert
        rows.ShouldBe(new object?[] { expected });
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - List reuse: Should keep the answer of an equality test between one list and itself")]
    [InlineData("LET xs = $xs RETURN xs = xs", true)]
    [InlineData("LET xs = $withNull RETURN xs = xs", null)]
    [InlineData("RETURN $m.items = $m.items", true)]
    public async Task Execute_SameList_ShouldCompareItsValuesAsync(string statement, object? expected)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-reuse-same", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var (_, rows) = await CountVisitsAsync(session, statement);

        // Assert
        rows.ShouldBe(new[] { expected });
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - List reuse: Should refuse a value past a limit whether or not its parts are known")]
    [InlineData("FOR k IN [1, 2, 3] LET y = [$half] LET z = [y, $half, k] RETURN size(z)")]
    [InlineData("FOR k IN [1, 2, 3] LET y = $half LET z = {a: y, b: y} RETURN z.a[0]")]
    [InlineData("FOR k IN [1, 2, 3] LET y = [$deep] LET z = [[[y]]] RETURN size(z)")]
    [InlineData("FOR k IN [1, 2, 3] LET y = $wide LET z = [y, y] RETURN size(z)")]
    public async Task Execute_ValuePastALimit_ShouldBeRefusedAsync(string statement)
    {
        // Arrange: two halves pass 65,536 values, the deep list has room for two more levels, and two wide ones pass 16 MiB.
        await using var engine = GraphDatabaseEngine.Create("list-reuse-limit", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => CountVisitsAsync(session, statement));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02013");
        AssertReleased(session);
    }

    private static Dictionary<string, object?> Parameters()
    {
        var values = Enumerable.Range(0, length).Select(i => (object?)(long)i).ToArray();
        var numbers = Enumerable.Range(0, 40).ToArray();
        return new()
        {
            ["ks"] = Enumerable.Range(0, 300).ToArray(),
            ["xs"] = values,
            ["i"] = 1L,
            ["m"] = new Dictionary<string, object?> { ["items"] = values, ["inner"] = new Dictionary<string, object?> { ["items"] = values } },
            ["rows"] = new object?[] { values, values },
            ["a"] = numbers,
            ["b"] = numbers.Select(i => (double)i).ToArray(),
            ["c"] = numbers.Select(i => (decimal)i).ToArray(),
            ["d"] = numbers.Select(i => i == 39 ? 40 : i).ToArray(),
            ["withNull"] = new object?[] { 1L, null, 2L },
            ["half"] = new object?[32_768],
            ["deep"] = Enumerable.Range(0, 61).Aggregate((object)new object?[40], (child, _) => new object?[] { child }),
            ["wide"] = Enumerable.Range(0, 64).Select(i => new string((char)('0' + i), 160_000)).ToArray(),
        };
    }

    private static async Task<(int Visits, List<object?> Rows)> CountVisitsAsync(GraphDatabaseSession session, string statement)
    {
        var parameters = Parameters().Where(entry => statement.Contains("$" + entry.Key, StringComparison.Ordinal)).ToDictionary();
        int visits = 0;
        GraphQueryMemory.CallContainerTestHook = (value, action) =>
        {
            // A measurement reports the root of the tree that it walked, and each list or map that it knew already.
            if (action == "measure") { visits += Elements(value); }
            else if (action == "known") { visits -= Elements(value); }
            else if (value is IList { Count: length }) { visits += action == "hash" ? length : 1; }
            return true;
        };
        try
        {
            var result = await session.ExecuteAsync(statement, parameters, CancellationToken.None);
            var rows = result is DatabaseResultSet set ? await ReadAsync(set) : [result.AffectedCount];
            return (visits, rows);
        }
        finally { GraphQueryMemory.CallContainerTestHook = null; }

        static int Elements(object? value) => value switch
        {
            IReadOnlyDictionary<string, object?> map => map.Values.Sum(Elements),
            IList { Count: length } => length,
            IList list => list.Cast<object?>().Sum(Elements),
            _ => 0,
        };
    }

    private static async Task<List<object?>> ReadAsync(DatabaseResultSet result)
    {
        await using (result)
        {
            var rows = new List<object?>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows.Add(row.GetValue(0)); }
            return rows;
        }
    }

    private static void AssertReleased(GraphDatabaseSession session)
    {
        var memory = session.LastStatementMetrics!.Memory;
        memory.RetainedBytes.ShouldBe(0);
        memory.ActiveLeases.ShouldBe(0);
        memory.RetainedBufferCapacity.ShouldBe(0);
    }
}
