using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

public sealed class SqlSystemViewHeaderTests
{
    private const string source = " FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'users' AND ORDINAL_POSITION = 1";
    private const string projection = "SELECT COLUMN_NAME, COLUMN_DEFAULT" + source;

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - System views: column headers and NULL defaults agree with the engine over TCP")]
    [InlineData(projection)]
    [InlineData("SELECT *" + source)]
    [InlineData("SELECT c.COLUMN_NAME, c.COLUMN_DEFAULT FROM INFORMATION_SCHEMA.COLUMNS c " +
        "JOIN users u ON u.id = c.ORDINAL_POSITION WHERE c.TABLE_NAME = 'users' AND u.id = 1")]
    [InlineData("SELECT COLUMN_NAME, COLUMN_DEFAULT FROM (" + projection + ") AS c")]
    [InlineData("WITH c AS (" + projection + ") SELECT COLUMN_NAME, COLUMN_DEFAULT FROM c")]
    [InlineData("SELECT COLUMN_NAME, COLUMN_DEFAULT FROM user_columns")]
    [InlineData(projection + " UNION ALL SELECT TYPE_NAME, TYPE_NAME FROM COHESION_SCHEMA.TYPES WHERE FALSE")]
    public async Task QueryAsync_SystemViewProjection_ShouldMatchSessionHeaderAndValues(string query)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: true);
        var token = SqlClientTestHarness.Timeout();
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.ExecuteAsync("CREATE VIEW user_columns AS " + projection, cancellationToken: token);
        var session = (SqlDatabaseSession)harness.Server.Sessions.ShouldHaveSingleItem().DatabaseSession!;

        // Act
        await using var local = (await session.ExecuteAsync(query, cancellationToken: token))
            .ShouldBeAssignableTo<DatabaseResultSet>();
        var remote = await connection.QueryAsync(query, cancellationToken: token);

        // Assert
        // Nullability belongs to the engine header. Compare every field carried by the wire.
        local.Columns.Single(c => c.Name == "COLUMN_NAME").IsNullable.ShouldBeFalse();
        local.Columns.Single(c => c.Name == "COLUMN_DEFAULT").IsNullable.ShouldBeTrue();
        remote.Columns.ShouldBe(local.Columns.Select(c => new SqlColumn(c.Name, c.Ordinal, c.Type, c.MaxLength, c.ElementType)));
        var row = remote.ShouldHaveSingleItem();
        row["COLUMN_NAME"].ShouldBe("id");
        row.IsNull("COLUMN_DEFAULT").ShouldBeTrue();
    }
}
