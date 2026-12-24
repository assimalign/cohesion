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
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphListWalkTests
{
    private const string limitMessage = "Graph values are limited to depth 64, 65536 values and 16777216 encoded bytes.";

    [Theory(DisplayName = "Cohesion Test [Graph] - A list forwarded inside a loop costs a bounded number of walks")]
    [InlineData("FOR x IN $xs LET y = size($xs) RETURN count(y)")]
    [InlineData("FOR x IN $xs LET y = $xs[0] RETURN count(y)")]
    [InlineData("LET xs = $xs FOR x IN xs LET y = xs[0] RETURN count(y)")]
    [InlineData("FOR x IN $xs INSERT (:P {a:x, n:size($xs)})")]
    [InlineData("LET xs = $xs FOR x IN xs INSERT (:P {a:x, n:size(xs)})")]
    [InlineData("FOR x IN $xs CALL (x) { RETURN $xs[x] AS y } RETURN count(y)")]
    [InlineData("LET xs = $xs FOR x IN xs CALL (xs) { RETURN xs[0] AS y } RETURN count(y)")]
    [InlineData("FOR x IN $xs LET y = $xs RETURN count(y)")]
    [InlineData("FOR x IN $xs LET y = CASE WHEN x >= 0 THEN $xs END RETURN count(y)")]
    [InlineData("FOR x IN $xs LET y = coalesce(NULL, $xs) RETURN count(y)")]
    [InlineData("FOR x IN $xs LET y = nullif($xs, NULL) RETURN count(y)")]
    [InlineData("FOR x IN $xs LET y = $xs[0..2] RETURN count(y)")]
    [InlineData("FOR x IN $xs RETURN x, $xs AS ys NEXT RETURN count(ys[0])")]
    [InlineData("FOR x IN $m.items LET y = $m.items[0] RETURN count(y)")]
    [InlineData("LET m = $m FOR x IN m.items LET y = m.items RETURN count(y)")]
    [InlineData("FOR x IN $nested[0] LET y = $nested[0] RETURN count(y)")]
    public async Task Execute_Loop_ShouldBoundListVisits(string statement)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-loops", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (int count in new[] { 100, 1_000 })
        {
            var values = Enumerable.Range(0, count).ToArray();
            var parameters = new Dictionary<string, object?>();
            if (statement.Contains("$m", StringComparison.Ordinal))
            {
                parameters["m"] = new Dictionary<string, object?> { ["items"] = values };
            }
            else if (statement.Contains("$nested", StringComparison.Ordinal)) { parameters["nested"] = new object[] { values }; }
            else { parameters["xs"] = values; }

            // Act
            var (visits, rows) = await CountVisitsAsync(session, statement, parameters, count);

            // Assert
            rows.ShouldBe(new object?[] { (long)count });
            visits.ShouldBeInRange(count, 10 * count);
            AssertReleased(session);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Query bodies share list snapshots and access proofs")]
    [InlineData("UNION ALL", "size($xs)")]
    [InlineData("UNION ALL", "$xs[0]")]
    [InlineData("CALL", "size($xs)")]
    [InlineData("CALL", "$xs[0]")]
    [InlineData("EXISTS", "size($xs)")]
    [InlineData("EXISTS", "$xs[0]")]
    public async Task Execute_Bodies_ShouldBoundListVisits(string kind, string expression)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-bodies", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT (:P)", cancellationToken: CancellationToken.None);
        foreach (int count in new[] { 100, 1_000 })
        {
            foreach (int bodies in new[] { 10, 100 })
            {
                var parameters = new Dictionary<string, object?> { ["xs"] = Enumerable.Range(1, count).ToArray() };
                string statement = kind switch
                {
                    "UNION ALL" => string.Join(" UNION ALL ", Enumerable.Repeat($"RETURN {expression} AS a", bodies)),
                    "CALL" => string.Concat(Enumerable.Range(0, bodies).Select(i => $"CALL {{ RETURN {expression} AS a{i} }} "))
                        + $"RETURN a{bodies - 1}",
                    _ => "RETURN " + string.Join(" AND ", Enumerable.Repeat($"EXISTS {{ (n:P) WHERE {expression} > 0 }}", bodies)),
                };

                // Act
                var (visits, rows) = await CountVisitsAsync(session, statement, parameters, count);

                // Assert
                rows.Count.ShouldBe(kind == "UNION ALL" ? bodies : 1);
                foreach (var value in rows)
                {
                    if (kind == "EXISTS") { value.ShouldBe(true); }
                    else { Convert.ToInt64(value).ShouldBe(expression == "size($xs)" ? count : 1); }
                }
                visits.ShouldBeInRange(count, 10 * count);
                AssertReleased(session);
            }
        }
    }

    private static async Task<(int Visits, List<object?> Rows)> CountVisitsAsync(GraphDatabaseSession session,
        string statement, Dictionary<string, object?> parameters, int count)
    {
        int visits = 0;
        GraphQueryMemory.CallContainerTestHook = (value, action) =>
        {
            // Measure walks an entire tree in the linked codec. Other hooks run once per child.
            if (action == "measure") { visits += MeasuredElements(value); }
            else if (value is IList list && list.Count == count) { visits++; }
            return true;
        };
        try
        {
            var result = await session.ExecuteAsync(statement, parameters, CancellationToken.None);
            var rows = result is DatabaseResultSet set ? await ReadAsync(set) : [result.AffectedCount];
            return (visits, rows);
        }
        finally { GraphQueryMemory.CallContainerTestHook = null; }

        int MeasuredElements(object? value)
        {
            if (value is IReadOnlyDictionary<string, object?> map) { return map.Values.Sum(MeasuredElements); }
            if (value is not IList list) { return 0; }
            return list.Count == count ? count : list.Cast<object?>().Sum(MeasuredElements);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - UNION ALL takes one snapshot across ten operands")]
    public async Task Execute_Union_ShouldCaptureOnce()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-union", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var values = new ChangingList();
        string statement = string.Join(" UNION ALL ", Enumerable.Repeat("RETURN $xs[0] AS a", 10));

        // Act
        var rows = await RowsAsync(session, statement, values);

        // Assert
        rows.ShouldBe(Enumerable.Repeat<object?>(2L, 10));
        values.Reads.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Two CALL bodies see the same captured value")]
    public async Task Execute_Calls_ShouldCaptureOnce()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-call", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var values = new ChangingList();

        // Act
        var rows = await RowsAsync(session,
            "CALL { RETURN $xs[0] AS a } CALL { RETURN @xs[0] AS b } RETURN [a, b]", values);

        // Assert
        rows.ShouldHaveSingleItem().ShouldBeOfType<object?[]>().ShouldBe(new object?[] { 2L, 2L });
        values.Reads.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Planning after a writer wait keeps the first parameter snapshot")]
    public async Task Execute_WaitingInsert_ShouldCaptureOnce()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = GraphDatabaseEngine.Create("list-write", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var holder = await database.CreateSessionAsync(token);
        await using var session = await database.CreateSessionAsync(token);
        await using var transaction = await holder.BeginTransactionAsync(token);
        await holder.ExecuteAsync("INSERT (:Held)", cancellationToken: token);
        var values = new ChangingList();
        var parameters = new Dictionary<string, object?> { ["xs"] = values };

        // Act
        var pending = session.ExecuteAsync("INSERT (n:P {a:$xs[0]}) RETURN n.a", parameters, token);
        pending.IsCompleted.ShouldBeFalse();
        values.Reads.ShouldBe(2);
        parameters["xs"] = new long[] { -1 };
        await transaction.RollbackAsync(token);
        var rows = await ReadAsync((DatabaseResultSet)await pending);

        // Assert
        rows.ShouldHaveSingleItem().ShouldBe(2L);
        values.Reads.ShouldBe(2);
        AssertReleased(session);
    }

    // Normalization checks types even in unused parameters. The second read captures the value.
    private sealed class ChangingList : ArrayList
    {
        public ChangingList() => Add(0L);

        internal int Reads { get; private set; }

        public override object? this[int index]
        {
            get => (long)++Reads;
            set => base[index] = value;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A repeated path group counts its root when a variable reads it")]
    public void Evaluate_PathGroup_ShouldEnforceValueLimit()
    {
        // Arrange
        var expression = new GqlVariableExpression("r", Location.Create(1, 1, 32, 33));
        object edge = new GraphRelationship(new(1), "R", new(1), new(2), new Dictionary<string, object?>());
        var group = Enumerable.Repeat(edge, 65_536).ToArray();
        var bindings = new Dictionary<string, object?> { ["r"] = group[..^1] };

        // Act
        var accepted = GraphExpressionEvaluator.Evaluate(expression, bindings, default);
        bindings["r"] = group;
        var failure = Should.Throw<DatabaseException>(() => GraphExpressionEvaluator.Evaluate(expression, bindings, default));

        // Assert
        accepted.ShouldBeOfType<object?[]>().Length.ShouldBe(65_535);
        AssertLimit(failure, "CG02013", 32);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - COLLECT_LIST counts the list itself at the aggregate")]
    public async Task Execute_Collection_ShouldEnforceValueLimit()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-aggregate", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var values = Enumerable.Range(0, 256).ToArray();
        const string prefix = "FOR x IN $xs FOR y IN $xs ";
        const string suffix = "WITH collect_list(y) AS items RETURN size(items)";

        // Act
        var accepted = await RowsAsync(session, prefix + "FILTER x + y > 0 " + suffix, values);
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, prefix + suffix, values));

        // Assert
        accepted.ShouldHaveSingleItem().ShouldBe(65_535L);
        AssertLimit(failure, "CG02013", prefix.Length + "WITH ".Length);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A parameter over a value limit fails at its first reference")]
    [InlineData("depth")]
    [InlineData("count")]
    [InlineData("bytes")]
    public async Task Execute_OversizeParameter_ShouldRefuseAtFirstUse(string limit)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-parameter", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        object value = limit switch
        {
            "depth" => Enumerable.Range(0, 65).Aggregate((object)1L, (child, _) => new object[] { child }),
            "count" => new object?[65_536],
            _ => new[] { new string('x', 16 * 1024 * 1024) },
        };
        const string statement = "CALL { RETURN size($xs) AS a } RETURN a";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, statement, value));

        // Assert
        AssertLimit(failure, "CG03003", statement.IndexOf('$'));
    }

    private static void AssertLimit(DatabaseException failure, string code, int start)
    {
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Message.ShouldBe(limitMessage);
        diagnostic.Start.ShouldBe(start);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A partially retained parameter returns both references on budget failure")]
    public async Task Execute_OverBudget_ShouldReleaseParameter()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-budget", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var parameters = new Dictionary<string, object?> { ["xs"] = Enumerable.Range(0, 1_000).ToArray() };
        var request = GraphQueryRequest.FromGql("LET y = $xs RETURN size(y)", parameters, new() { MemoryBytes = 64 * 1024 });

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(request, CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05020");
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Cancellation during the first retain unwinds both owners")]
    public async Task Execute_CanceledWalk_ShouldReleaseParameter()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        await using var engine = GraphDatabaseEngine.Create("list-cancel", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var parameters = new Dictionary<string, object?> { ["xs"] = Enumerable.Range(0, 1_000).ToArray() };
        int visits = 0;
        GraphQueryMemory.CallContainerTestHook = (value, action) =>
        {
            if (action == "retain" && value is IList { Count: 1_000 } && ++visits == 500) { cancellation.Cancel(); }
            return true;
        };
        try
        {
            // Act
            var failure = await Should.ThrowAsync<OperationCanceledException>(async () =>
                await session.ExecuteAsync("LET y = $xs RETURN size(y)", parameters, cancellation.Token));

            // Assert
            failure.CancellationToken.ShouldBe(cancellation.Token);
            visits.ShouldBe(500);
            AssertReleased(session);
        }
        finally { GraphQueryMemory.CallContainerTestHook = null; }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Closing after the first row releases the kept parameter")]
    public async Task Execute_EarlyClose_ShouldReleaseParameter()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-reader", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var parameters = new Dictionary<string, object?> { ["xs"] = Enumerable.Range(0, 1_000).ToArray() };

        // Act
        await using (var result = (DatabaseResultSet)await session.ExecuteAsync(
            "FOR x IN $xs LET y = $xs RETURN y[x]", parameters, CancellationToken.None))
        {
            await using var rows = result.GetRowsAsync(CancellationToken.None).GetAsyncEnumerator();
            (await rows.MoveNextAsync()).ShouldBeTrue();
            rows.Current.GetValue(0).ShouldBe(0);
        }

        // Assert
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Keeping the parameter or its variable has the same memory peak")]
    public async Task Execute_Alias_ShouldChargeOneList()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("list-peak", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var values = Enumerable.Range(0, 1_000).ToArray();

        // Act
        var direct = await RowsAsync(session, "FOR x IN $xs LET y = $xs RETURN count(y)", values);
        long peak = session.LastStatementMetrics!.Memory.PeakRetainedBytes;
        AssertReleased(session);
        // Compare identical layouts. Adding an outer LET changes the slot and iterator grants.
        const string prefix = "LET xs = $xs FOR x IN xs LET y = ";
        var parameter = await RowsAsync(session, prefix + "$xs RETURN count(y)", values);
        long parameterPeak = session.LastStatementMetrics!.Memory.PeakRetainedBytes;
        AssertReleased(session);
        var alias = await RowsAsync(session, prefix + "xs RETURN count(y)", values);

        // Assert
        direct.ShouldBe(new object?[] { 1_000L });
        parameter.ShouldBe(direct);
        alias.ShouldBe(direct);
        peak.ShouldBe(146_672L);
        parameterPeak.ShouldBe(session.LastStatementMetrics!.Memory.PeakRetainedBytes);
        AssertReleased(session);
    }

    private static void AssertReleased(GraphDatabaseSession session)
    {
        var memory = session.LastStatementMetrics!.Memory;
        memory.RetainedBytes.ShouldBe(0);
        memory.ActiveLeases.ShouldBe(0);
        memory.RetainedBufferCapacity.ShouldBe(0);
    }

    private static async Task<List<object?>> RowsAsync(GraphDatabaseSession session, string statement, object values)
    {
        var parameters = new Dictionary<string, object?> { ["xs"] = values };
        return await ReadAsync((DatabaseResultSet)await session.ExecuteAsync(statement, parameters, CancellationToken.None));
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
}
