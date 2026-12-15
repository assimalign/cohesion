using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

public sealed class SqlEnumWireTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Enum parameters and results use text in process and over both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_EnumPosition_ShouldExchangeLabels(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout();
        harness.Engine.TryGetDatabase(SqlClientTestHarness.DatabaseName, out var database).ShouldBeTrue();
        await using var session = await database!.CreateSessionAsync(token);
        await using var connection = await harness.Client.ConnectAsync(token);
        await session.ExecuteAsync("CREATE TYPE mood AS ENUM ('Zulu','blue','青')", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE t(v mood PRIMARY KEY)", cancellationToken: token);
        foreach (string label in new[] { "青", "Zulu", "blue" })
        {
            var parameters = new Dictionary<string, object?> { ["v"] = label };
            var inserted = await connection.QueryAsync("INSERT INTO t VALUES (@v) RETURNING v", parameters, token);
            inserted.Columns.Single().Type.ShouldBe(DatabaseType.String);
            inserted.ShouldHaveSingleItem().GetValue(0).ShouldBe(label);
            const string sql = "SELECT v, @v::mood FROM t WHERE v = @v";
            await using var local = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, token);
            local.Columns.ShouldAllBe(c => c.Type == DatabaseType.String);
            int count = 0;
            await foreach (var row in local.GetRowsAsync(token))
            {
                row.GetValue(0).ShouldBeOfType<string>().ShouldBe(label);
                row.GetString(1).ShouldBe(label);
                count++;
            }
            count.ShouldBe(1);
            var wire = await connection.QueryAsync(sql, parameters, token);
            wire.Columns.ShouldAllBe(c => c.Type == DatabaseType.String);
            wire.ShouldHaveSingleItem().GetValue(0).ShouldBeOfType<string>().ShouldBe(label);
            wire[0].GetString(1).ShouldBe(label);
        }

        await session.ExecuteAsync("ALTER TYPE mood RENAME VALUE 'blue' TO 'azure'", cancellationToken: token);
        await session.ExecuteAsync("ALTER TYPE mood ADD VALUE 'new' BEFORE 'azure'", cancellationToken: token);
        await connection.QueryAsync("INSERT INTO t VALUES ('new') RETURNING v", null, token);
        var ordered = await connection.QueryAsync("SELECT v FROM t ORDER BY v", null, token);
        ordered.Columns.Single().Type.ShouldBe(DatabaseType.String);
        ordered.Select(row => row.GetString(0)).ShouldBe(["Zulu", "new", "azure", "青"]);
    }
}
