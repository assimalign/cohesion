using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises table reads and function replacement through the two SQL transports.
/// </summary>
public sealed class SqlFunctionWireTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - SQL function results and refusals should survive both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_ReplacedTableReader_ShouldUseNewBodyAndKeepConnectionUsable(bool tcp)
    {
        // Arrange
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = ceiling.Token;
        await using var engine = SqlDatabaseEngine.Create("function-wire", new());
        await engine.CreateDatabaseAsync("db", token);
        await using IDuplexConnectionListener listener = tcp
            ? TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0))
            : new InMemoryConnectionListener();
        await using var server = SqlDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(token);
        await using var client = SqlClient.Create(new()
        {
            Settings = new DatabaseConnectionSettings { Database = "db", Principal = "reader", EndPoint = listener.EndPoint },
            ConnectionFactory = tcp ? new TcpConnectionFactory() : ((InMemoryConnectionListener)listener).CreateFactory(),
        });
        await using var connection = await client.ConnectAsync(token);
        await connection.ExecuteAsync("CREATE TABLE rates(id INT,amount INT)", cancellationToken: token);
        await connection.ExecuteAsync("INSERT INTO rates VALUES (1,20),(2,30)", cancellationToken: token);
        await connection.ExecuteAsync("CREATE FUNCTION rate_at(p INT) RETURNS INT LANGUAGE SQL RETURN p", cancellationToken: token);
        await connection.ExecuteAsync("CREATE VIEW price_list AS SELECT id,rate_at(id) AS price FROM rates", cancellationToken: token);
        const string query = "SELECT price FROM price_list ORDER BY id";
        (await connection.QueryAsync(query, cancellationToken: token))[0][0].ShouldBe(1);

        // Act
        await connection.ExecuteAsync("CREATE OR REPLACE FUNCTION rate_at(p INT) RETURNS INT STABLE LANGUAGE SQL STRICT " +
            "BEGIN ATOMIC RETURN (SELECT amount FROM rates WHERE p IS NULL OR id >= p); END", cancellationToken: token);
        var cardinality = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.QueryAsync("SELECT rate_at(1)", cancellationToken: token));
        var change = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.ExecuteAsync("CREATE OR REPLACE FUNCTION rate_at(p INT) RETURNS BIGINT LANGUAGE SQL RETURN CAST(p AS BIGINT)", cancellationToken: token));

        // Assert
        cardinality.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02046");
        cardinality.ConnectionUsable.ShouldBeTrue();
        change.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03304");
        change.ConnectionUsable.ShouldBeTrue();
        var row = (await connection.QueryAsync("SELECT rate_at(2),rate_at(3),rate_at(NULL)", cancellationToken: token))[0];
        row[0].ShouldBe(30);
        row[1].ShouldBeNull();
        row[2].ShouldBeNull();
        await connection.ExecuteAsync("CREATE OR REPLACE FUNCTION rate_at(p INT) RETURNS INT LANGUAGE SQL STABLE " +
            "RETURN (SELECT amount + 1 FROM rates WHERE id = p)", cancellationToken: token);
        var prices = await connection.QueryAsync(query, cancellationToken: token);
        prices.Count.ShouldBe(2);
        prices[0][0].ShouldBe(21);
        prices[1][0].ShouldBe(31);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Table functions and VALUES preserve types and diagnostics over both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_TableFunctionSource_ShouldPreserveColumnsAndRecoverFromErrors(bool tcp)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout(30);
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.ExecuteAsync("CREATE FUNCTION ids(p INT) RETURNS SETOF INT LANGUAGE SQL STABLE " +
            "BEGIN ATOMIC SELECT id FROM users WHERE id<=p ORDER BY id; END", cancellationToken: token);

        // Act
        var error = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.QueryAsync("SELECT * FROM generate_series(1,5,0)", cancellationToken: token));
        var rows = await connection.QueryAsync("SELECT v.n,r.id,r.pos FROM (VALUES (0),(2)) v(n) " +
            "LEFT JOIN ids(v.n) WITH ORDINALITY r(id,pos) ON TRUE ORDER BY v.n,r.pos", cancellationToken: token);

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02091");
        error.ConnectionUsable.ShouldBeTrue();
        rows.Columns[1].Type.ShouldBe(DatabaseType.Int32);
        rows.Columns[2].Name.ShouldBe("pos");
        rows.Columns[2].Type.ShouldBe(DatabaseType.Int64);
        rows.Count.ShouldBe(3);
        rows[0][1].ShouldBeNull();
        rows[0][2].ShouldBeNull();
        rows[1][1].ShouldBe(1);
        rows[1][2].ShouldBe(1L);
        rows[2][1].ShouldBe(2);
        rows[2][2].ShouldBe(2L);
    }
}
