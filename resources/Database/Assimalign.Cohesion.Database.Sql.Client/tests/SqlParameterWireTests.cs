using System.Collections.Generic;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Protocol;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

public sealed class SqlParameterWireTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Vector and spatial parameters and column names fail and the next query succeeds")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_UnsupportedParameter_ShouldRefuseAndKeepConnection(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout();
        await using var connection = await harness.Client.ConnectAsync(token);
        foreach (object value in new object[] { DatabaseVector.Create([1f, 2f]),
            DatabaseGeometry.Parse("POINT(1 2)"), DatabaseGeography.Parse("POINT(1 2)") })
        {
            var parameters = new Dictionary<string, object?> { ["v"] = value };
            foreach (string sql in new[] { "SELECT $v FROM users", "SELECT id FROM users" })
            {
                var failure = await Should.ThrowAsync<SqlClientException>(async () => await connection.QueryAsync(sql, parameters, token));
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05057");
                failure.ConnectionUsable.ShouldBeTrue();
            }
        }
        var column = await Should.ThrowAsync<SqlClientException>(async () => await connection.ExecuteAsync("CREATE TABLE embeddings (v VECTOR)", cancellationToken: token));
        column.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02010");
        (await connection.QueryAsync("SELECT id FROM users WHERE id = 1", cancellationToken: token)).ShouldHaveSingleItem().GetInt32("id").ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Client] - Parameters: sigils bind through the in-memory wire and missing values keep the connection")]
    public async Task QueryAsync_ParameterContract_ShouldBindAndKeepConnectionAsync()
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        var command = new SqlCommand("SELECT name FROM users WHERE id = $id");
        command.Parameters.Add("@id", 2);

        // Act / Assert
        (await connection.QueryAsync(command, SqlClientTestHarness.Timeout())).ShouldHaveSingleItem().GetString("name").ShouldBe("grace");
        await connection.ExecuteAsync("CREATE TABLE empty_parameters (id INT)", cancellationToken: SqlClientTestHarness.Timeout());
        var failure = await Should.ThrowAsync<SqlClientException>(async () => await connection.QueryAsync(
            "SELECT id FROM empty_parameters WHERE id = $missing", cancellationToken: SqlClientTestHarness.Timeout()));
        failure.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
        failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        failure.Diagnostics.ShouldContain(item => item.Code == "CS01020");
        failure.Message.ShouldNotContain("CS01020:", Case.Sensitive);
        failure.ConnectionUsable.ShouldBeTrue();
        (await connection.QueryAsync("SELECT id FROM users WHERE id = 1", cancellationToken: SqlClientTestHarness.Timeout()))
            .ShouldHaveSingleItem().GetInt32("id").ShouldBe(1);
    }
}
