using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

public sealed class GraphConstraintWireTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Constraints: GQL schema metadata and enforcement cross InMemory and TCP")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_GqlConstraints_ShouldListEnforceDropAndReuseSessionAsync(bool tcp)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync(tcp);
        await using var local = await harness.Database.CreateSessionAsync(harness.Token);
        await local.ExecuteAsync("CREATE LABEL N", cancellationToken: harness.Token);
        await local.ExecuteAsync("CREATE RELATIONSHIP TYPE T", cancellationToken: harness.Token);
        await local.ExecuteAsync("CREATE CONSTRAINT node_type FOR (n:N) REQUIRE n.p IS :: INT64", cancellationToken: harness.Token);
        await local.ExecuteAsync("CREATE CONSTRAINT node_exists FOR (n:N) REQUIRE n.p IS NOT NULL", cancellationToken: harness.Token);
        await local.ExecuteAsync("CREATE CONSTRAINT edge_exists FOR ()-[n:T]-() REQUIRE n.p IS NOT NULL", cancellationToken: harness.Token);
        await local.ExecuteAsync("CREATE INDEX index FOR (n:N) ON (n.p)", cancellationToken: harness.Token);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        Guid session = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        // Act / Assert
        var label = (Guid)(await connection.QueryAsync("SHOW LABELS", cancellationToken: harness.Token)).ShouldHaveSingleItem()[1]!;
        var type = (Guid)(await connection.QueryAsync("SHOW RELATIONSHIP TYPES", cancellationToken: harness.Token)).ShouldHaveSingleItem()[1]!;
        label.ShouldNotBe(Guid.Empty);
        type.ShouldNotBe(Guid.Empty);
        type.ShouldNotBe(label);
        var properties = await connection.QueryAsync("SHOW PROPERTY KEYS", cancellationToken: harness.Token);
        properties.Select(row => row.ToArray()).ToArray().ShouldBe(new object?[][]
        {
            ["graph", "LABEL", label, "N", "p", "Int64", true],
            ["graph", "RELATIONSHIP TYPE", type, "T", "p", null, true],
        });
        var ownership = await connection.QueryAsync("SHOW OBJECT OWNERSHIP", cancellationToken: harness.Token);
        ownership.Where(row => Equals(row[4], "CONSTRAINT")).Select(row => row[5]).ShouldBe(new object?[] { "node_exists", "node_type", "edge_exists" });
        (await connection.QueryAsync("SHOW INDEXES", cancellationToken: harness.Token)).ShouldHaveSingleItem()[3].ShouldBe("index");
        foreach (string query in new[] { "INSERT (:N)", "INSERT (:N {p:'bad'})", "INSERT ()-[:T]->()" })
        {
            var failure = await Should.ThrowAsync<GraphClientException>(async () => await connection.ExecuteAsync(query, cancellationToken: harness.Token));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
            harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
        }
        await connection.ExecuteAsync("INSERT (a:N {p:1})-[:T {p:TRUE}]->(a)", cancellationToken: harness.Token);
        await local.ExecuteAsync("DROP CONSTRAINT node_exists", cancellationToken: harness.Token);
        await connection.ExecuteAsync("MATCH (n:N) REMOVE n.p", cancellationToken: harness.Token);
        var remaining = await connection.QueryAsync("SHOW PROPERTY KEYS", cancellationToken: harness.Token);
        remaining[0][5].ShouldBe("Int64");
        remaining[0][6].ShouldBe(false);
        await local.ExecuteAsync("DROP INDEX index", cancellationToken: harness.Token);
        (await connection.QueryAsync("SHOW INDEXES", cancellationToken: harness.Token)).ShouldBeEmpty();
        await connection.ExecuteAsync("MATCH (n:N) DETACH DELETE n", cancellationToken: harness.Token);
        (await connection.QueryAsync("MATCH (n) RETURN count(*)", cancellationToken: harness.Token)).ShouldHaveSingleItem()[0].ShouldBe(0L);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
    }
}
