using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

public sealed class GraphCallSubqueryWireTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Client] - CALL results, optional NULLs and scoped errors round-trip on one session")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_Call_ShouldRoundTripAndReuseSession(bool tcp)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        var id = harness.Server.Sessions.ShouldHaveSingleItem().Id;
        await connection.ExecuteAsync("INSERT (:N {k:1}),(:N {k:2})", cancellationToken: harness.Token);
        // Act / Assert
        var result = await connection.QueryAsync("FOR x IN [1,3] OPTIONAL CALL (x) { MATCH (n:N {k:x}) RETURN n.k AS y } RETURN x,y ORDER BY x", cancellationToken: harness.Token);
        result.Count.ShouldBe(2); result[0].ToArray().ShouldBe(new object?[] { 1L, 1L });
        result[1].ToArray().ShouldBe(new object?[] { 3L, null });
        var typed = await connection.QueryAsync("OPTIONAL CALL () { FILTER FALSE RETURN 1 AS y } RETURN y", cancellationToken: harness.Token);
        typed.Columns.ShouldHaveSingleItem().Type.ShouldBe(DatabaseType.Int64);
        typed.ShouldHaveSingleItem()[0].ShouldBeNull();
        var required = await connection.QueryAsync("CALL () { RETURN 1 AS y } RETURN y", cancellationToken: harness.Token);
        required.Columns.ShouldHaveSingleItem().Type.ShouldBe(DatabaseType.Int64);
        required.ShouldHaveSingleItem()[0].ShouldBe(1L);
        (await connection.QueryAsync("CALL () { RETURN 1 AS y UNION RETURN 2 AS y } CALL (y) { RETURN y+1 AS z } RETURN z ORDER BY z", cancellationToken: harness.Token))
            .Select(row => row[0]).ShouldBe(new object?[] { 2L, 3L });
        var paths = 0;
        await foreach (var path in connection.QueryPathsAsync("CALL () { MATCH (n:N) RETURN n AS entity } RETURN entity", cancellationToken: harness.Token))
        { path.Nodes.ShouldHaveSingleItem(); paths++; }
        paths.ShouldBe(2);
        foreach (var item in new[] {
            ("LET x=1 CALL (x) { RETURN x } RETURN x", "CG01024"),
            ("LET x=1 CALL () { RETURN x AS y } RETURN y", "CG05001"),
            ("CALL { MATCH (n) } RETURN 1", "CG00002"),
            ("CALL proc() YIELD y RETURN y", "CK00001"),
            ("CALL { RETURN 1 AS y } IN TRANSACTIONS RETURN y", "CK00001"),
        })
        {
            var error = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(item.Item1, cancellationToken: harness.Token));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(item.Item2);
            (await connection.QueryAsync("RETURN 7", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0].ShouldBe(7L);
            harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(id);
        }
        (await connection.QueryAsync("MATCH (n:N) RETURN count(*)", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0].ShouldBe(2L);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - writing CALL returns per-invocation values and unit CALL counts on both transports (#1807)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_WritingAndUnitCall_ShouldReturnOrderedRowsAndAffectedCounts(bool tcp)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        var token = harness.Token;
        var session = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        // Act
        var rows = await connection.QueryAsync(
            "FOR k IN [2,1,2] CALL (k) { MERGE (n:CallKey {k:k}) ON CREATE SET n.hits=1 ON MATCH SET n.hits=n.hits+1 RETURN n.hits AS seen } RETURN k,seen",
            cancellationToken: token);
        var affected = await connection.ExecuteAsync(
            "FOR k IN [2,1] CALL (k) { MATCH (n:CallKey {k:k}) SET n.checked=TRUE }", cancellationToken: token);

        // Assert
        rows.Select(row => row[0]).ShouldBe(new object?[] { 2L, 1L, 2L });
        rows.Select(row => row[1]).ShouldBe(new object?[] { 1L, 1L, 2L });
        rows.AffectedCount.ShouldBe(3);
        affected.ShouldBe(2);
        (await connection.QueryAsync("MATCH (n:CallKey {checked:TRUE}) RETURN count(n)", cancellationToken: token))
            .ShouldHaveSingleItem()[0].ShouldBe(2L);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Client] - composite and path refusals for writing CALL preserve the authenticated session (#1807)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_InadmissibleWritingCall_ShouldPreserveGraphAndSession(bool tcp)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        var token = harness.Token;
        var session = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        // Act
        var composite = await Should.ThrowAsync<GraphClientException>(async () => await connection.QueryAsync(
            "RETURN 1 AS k UNION ALL CALL () { INSERT (:Blocked) } RETURN 2 AS k", cancellationToken: token));
        var paths = await Should.ThrowAsync<GraphClientException>(async () =>
        {
            await foreach (var path in connection.QueryPathsAsync(
                "CALL () { INSERT (n:Blocked) RETURN n AS entity } RETURN entity", cancellationToken: token)) { }
        });

        // Assert
        composite.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05033");
        paths.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05001");
        (await connection.QueryAsync("MATCH (n) RETURN count(n)", cancellationToken: token))
            .ShouldHaveSingleItem()[0].ShouldBe(0L);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
    }
}
