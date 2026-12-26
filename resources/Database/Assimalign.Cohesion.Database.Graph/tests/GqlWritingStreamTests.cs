using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GqlWritingStreamTests
{
    private const int nodes = 2_000;

    [Theory(DisplayName = "Cohesion Test [Graph] - Writing statement: Should read only what a LIMIT before the write needs")]
    [InlineData("MATCH (n:N) WITH n LIMIT 5 SET n.done = 1", 5)]
    [InlineData("MATCH (n:N) WHERE n.k >= 0 LET x = n.k * 2 FILTER x >= 0 WITH n, x LIMIT 5 SET n.done = x", 5)]
    [InlineData("MATCH (n:N) RETURN n LIMIT 5 NEXT SET n.done = 1", 5)]
    [InlineData("MATCH (n:N) WITH n OFFSET 3 LIMIT 5 SET n.done = 1", 8)]
    [InlineData("MATCH (n:N) FOR x IN [1, 2] WITH n, x LIMIT 10 SET n.done = x", 5)]
    [InlineData("MATCH (n:N) CALL (n) { RETURN n.k AS x } WITH n, x LIMIT 5 SET n.done = x", 5)]
    [InlineData("MATCH (n:N) WITH n LIMIT 5 INSERT (:Copy {k: n.k})", 5)]
    [InlineData("MATCH (n:N) WITH n LIMIT 5 DETACH DELETE n", 5)]
    [InlineData("MATCH (n:N) WITH n LIMIT 5 MERGE (:Copy {k: n.k})", 5)]
    [InlineData("MATCH (n:N) WITH n LIMIT 5 CALL (n) { INSERT (:Copy {k: n.k}) }", 5)]
    [InlineData("MATCH (n:N) WITH n LIMIT 0 SET n.done = 1", 0)]
    public async Task Execute_LimitBeforeAWrite_ShouldStopReadingAsync(string statement, int read)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("write-limit", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session);

        // Act
        var result = await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);

        // Assert: a write adds a few units for each of its rows. Reading every node takes 2,000.
        result.AffectedCount.ShouldBe(Math.Min(read, 5));
        session.LastStatementMetrics!.Physical.ShouldBeInRange(read, read + 50);
        session.LastStatementMetrics.Memory.PeakRetainedBytes.ShouldBeLessThan(32 * 1024);
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Writing statement: Should hold only the rows that reach the write")]
    [InlineData("MATCH (n:N) FILTER n.k % 100 = 0 SET n.done = 1", 20)]
    [InlineData("MATCH (n:N) LET x = n.text || '!' FILTER n.k % 100 = 0 SET n.done = 1", 20)]
    [InlineData("MATCH (n:N) WITH n ORDER BY n.k DESC LIMIT 20 SET n.done = 1", 20)]
    [InlineData("MATCH (n:N) WITH n.k % 20 AS g, count(*) AS c INSERT (:Copy {k: g, c: c})", 20)]
    [InlineData("MATCH (n:N) RETURN DISTINCT n.k % 20 AS g NEXT INSERT (:Copy {k: g})", 20)]
    [InlineData("MATCH (n:N) FILTER n.k % 100 = 0 MATCH (m:N) WHERE m.k = n.k SET m.done = 1", 20)]
    [InlineData("MATCH (n:N) CALL (n) { RETURN n.k AS x } FILTER x % 100 = 0 SET n.done = x", 20)]
    [InlineData("INSERT (:First) MATCH (n:N) FILTER n.k % 100 = 0 SET n.done = 1", 21)]
    public async Task Execute_ReadingStagesBeforeAWrite_ShouldPassOnOneRowAtATimeAsync(string statement, int affected)
    {
        // Arrange: a complete table of 2,000 nodes takes more than 1 MiB.
        await using var engine = GraphDatabaseEngine.Create("write-memory", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session);
        var request = GraphQueryRequest.FromGql(statement, null, new() { MemoryBytes = 128 * 1024 });

        // Act
        var result = await session.ExecuteAsync(request, CancellationToken.None);

        // Assert
        result.AffectedCount.ShouldBe(affected);
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Writing statement: Should make room for the next table while it reads the last one")]
    [InlineData("MATCH (n:N) SET n.done = 1 WITH n FILTER n.k >= 0 SET n.done = 2")]
    [InlineData("MATCH (n:N) SET n.done = 1 LET x = n.k SET n.done = 2")]
    [InlineData("MATCH (n:N) SET n.done = 1 WITH n ORDER BY n.k SET n.done = 2")]
    public async Task Execute_ReadingStagesBetweenWrites_ShouldHoldOneTableAsync(string statement)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("write-table", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session);
        await session.ExecuteAsync("MATCH (n:N) SET n.done = 1", cancellationToken: CancellationToken.None);
        long single = session.LastStatementMetrics!.Memory.PeakRetainedBytes;

        // Act
        var result = await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);

        // Assert
        result.AffectedCount.ShouldBe(nodes);
        session.LastStatementMetrics!.Memory.PeakRetainedBytes.ShouldBeLessThan(single * 3 / 2);
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Writing statement: Should release what one stage has collected before the next stage")]
    [InlineData("WITH DISTINCT x + {0} AS x ")]
    [InlineData("WITH x + {0} AS x, count(*) AS c ")]
    [InlineData("WITH x + {0} AS x ORDER BY x DESC ")]
    public async Task Execute_SeveralCollectingStages_ShouldHoldTheRowsOfOneAsync(string stage)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("write-collect", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session);
        async Task<long> PeakAsync(int stages)
        {
            string repeated = string.Concat(Enumerable.Range(1, stages).Select(number => stage.Replace("{0}", number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)));
            var result = await session.ExecuteAsync($"MATCH (n:N) LET x = n.k {repeated} FILTER x % 100 = 0 INSERT (:Copy {{k: x}})", cancellationToken: CancellationToken.None);
            result.AffectedCount.ShouldBe(20);
            return session.LastStatementMetrics!.Memory.PeakRetainedBytes;
        }

        // Act
        long one = await PeakAsync(1);
        long eight = await PeakAsync(8);

        // Assert
        eight.ShouldBeLessThan(one * 5 / 4);
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Writing statement: Should finish reading before it writes and finish writing before it reads")]
    [InlineData("MATCH (n:N) INSERT (:N {k: n.k + 10})", 10, 20)]
    [InlineData("MATCH (n:N) LET x = n.k FILTER x >= 0 INSERT (:N {k: x + 10})", 10, 20)]
    [InlineData("MATCH (n:N) RETURN n NEXT INSERT (:N {k: n.k + 10})", 10, 20)]
    [InlineData("MATCH (n:N) INSERT (:N {k: n.k + 10}) WITH count(*) AS c MATCH (m:N) INSERT (:N {k: m.k + 20})", 30, 40)]
    [InlineData("MATCH (n:N) INSERT (:N {k: n.k + 10}) WITH n LIMIT 1 MATCH (m:N) INSERT (:N {k: m.k + 20})", 30, 40)]
    [InlineData("MATCH (n:N) CALL (n) { INSERT (:N {k: n.k + 10}) } WITH n LIMIT 1 MATCH (m:N) FILTER m.k >= 10 DETACH DELETE m", 20, 10)]
    [InlineData("MATCH (n:N) SET n.k = n.k + 1 WITH n MATCH (m:N) WHERE m.k = n.k + 1 INSERT (:Copy {k: m.k})", 19, 10)]
    public async Task Execute_ReadsAndWrites_ShouldNotMixAsync(string statement, int affected, int left)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("write-order", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("FOR k IN [0, 1, 2, 3, 4, 5, 6, 7, 8, 9] INSERT (:N {k: k})", cancellationToken: CancellationToken.None);

        // Act
        var result = await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);

        // Assert
        result.AffectedCount.ShouldBe(affected);
        (await ReadAsync(session, "MATCH (n:N) RETURN count(*)")).ShouldBe([(long)left]);
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Writing statement: Should raise the error of a row only when it reads that row")]
    [InlineData("MATCH (n:N) LET x = 10 / (n.k - 1000) WITH n, x LIMIT 5 SET n.done = x", null)]
    [InlineData("MATCH (n:N) LET x = 10 / (n.k - 3) WITH n, x LIMIT 5 SET n.done = x", "CG02013")]
    [InlineData("MATCH (n:N) LET x = 10 / (n.k - 1000) SET n.done = x", "CG02013")]
    [InlineData("MATCH (n:N) SET n.done = 1 WITH n LET x = 10 / (n.k - 1000) SET n.done = x", "CG02013")]
    public async Task Execute_FailingRow_ShouldWriteNothingAsync(string statement, string? code)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("write-error", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session);

        // Act
        string? failure = null;
        try { await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None); }
        catch (DatabaseException error) { failure = error.Diagnostics.ShouldHaveSingleItem().Code; }
        AssertReleased(session);

        // Assert
        failure.ShouldBe(code);
        (await ReadAsync(session, "MATCH (n:N) WHERE n.done IS NOT NULL RETURN count(*)")).ShouldBe([code is null ? 5L : 0L]);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Writing statement: Should give a RETURN the rows of its reading stages in their order")]
    [InlineData("INSERT (:First) MATCH (n:N) WITH n LIMIT 4 RETURN n.k", new object[] { 0L, 1L, 2L, 3L })]
    [InlineData("MATCH (n:N) WITH n LIMIT 4 SET n.done = 1 WITH n OFFSET 1 LIMIT 2 RETURN n.k", new object[] { 1L, 2L })]
    [InlineData("MATCH (n:N) WITH n LIMIT 2 SET n.done = 1 FOR x IN [10, 20] LET y = n.k + x RETURN y", new object[] { 10L, 20L, 11L, 21L })]
    [InlineData("INSERT (:First) NEXT FOR x IN [1, 2] RETURN x", new object[] { 1L, 2L })]
    [InlineData("INSERT (:First) WITH 1 AS one MATCH (n:N) FILTER n.k < 2 NEXT FOR x IN [1, 2] RETURN x", new object[] { 1L, 2L })]
    [InlineData("INSERT (:First) WITH 1 AS one MATCH (n:N) WHERE n.k < 0 NEXT FOR x IN [1, 2] RETURN x", new object[] { 1L, 2L })]
    public async Task Execute_Return_ShouldKeepTheRowsAsync(string statement, object[] expected)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("write-return", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertAsync(session);

        // Act
        var rows = await ReadAsync(session, statement);

        // Assert
        rows.ShouldBe(expected);
        AssertReleased(session);
    }

    private static async Task InsertAsync(GraphDatabaseSession session)
    {
        for (int start = 0; start < nodes; start += 500)
        {
            var rows = Enumerable.Range(start, 500).Select(k => (object?)(long)k).ToArray();
            await session.ExecuteAsync("FOR k IN $rows INSERT (:N {k: k, text: 'a text of the node, long enough to count'})",
                new Dictionary<string, object?> { ["rows"] = rows }, CancellationToken.None);
        }
    }

    private static async Task<List<object?>> ReadAsync(GraphDatabaseSession session, string statement)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);
        var rows = new List<object?>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows.Add(row.GetValue(0)); }
        return rows;
    }

    private static void AssertReleased(GraphDatabaseSession session)
    {
        var memory = session.LastStatementMetrics!.Memory;
        memory.RetainedBytes.ShouldBe(0);
        memory.ActiveLeases.ShouldBe(0);
        memory.RetainedBufferCapacity.ShouldBe(0);
    }
}
