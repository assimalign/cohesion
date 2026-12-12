using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Sql.Client;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlIndexIncludeWireTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - INCLUDE creation and metadata travel over both SQL transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_IndexColumns_ShouldDistinguishIncludedColumns(bool tcp)
    {
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("include-wire", new());
        await engine.CreateDatabaseAsync("db", token);
        await using IDuplexConnectionListener listener = tcp
            ? TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0))
            : new InMemoryConnectionListener();
        await using var server = SqlDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(token);
        await using var client = SqlClient.Create(new()
        {
            Settings = new DatabaseConnectionSettings { Database = "db", Principal = "include", EndPoint = listener.EndPoint },
            ConnectionFactory = tcp ? new TcpConnectionFactory() : ((InMemoryConnectionListener)listener).CreateFactory(),
        });
        await using var connection = await client.ConnectAsync(token);
        await connection.ExecuteAsync("CREATE TABLE t(k INT, v VARCHAR(20))", cancellationToken: token);
        await connection.ExecuteAsync("INSERT INTO t VALUES(1,'one')", cancellationToken: token);
        await connection.ExecuteAsync("CREATE UNIQUE INDEX ix ON t(k DESC) INCLUDE(v)", cancellationToken: token);

        foreach (string schema in new[] { "COHESION_SCHEMA", "INFORMATION_SCHEMA" })
        {
            var rows = await connection.QueryAsync($"SELECT COLUMN_NAME, DIRECTION, NULL_PLACEMENT FROM {schema}.INDEXES WHERE INDEX_NAME='ix' ORDER BY ORDINAL_POSITION", cancellationToken: token);
            rows.Count.ShouldBe(2);
            rows[0][0].ShouldBe("k");
            rows[0][1].ShouldBe("DESC");
            rows[1][0].ShouldBe("v");
            rows[1][1].ShouldBe("INCLUDE");
            rows[1][2].ShouldBeNull();
        }
    }
}
