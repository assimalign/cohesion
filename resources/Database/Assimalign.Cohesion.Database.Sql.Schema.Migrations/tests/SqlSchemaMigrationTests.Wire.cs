using System;
using System.Linq;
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
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Both transports expose the upgraded indexed column and preserved INCLUDE payload")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_WidenedIndexedColumn_ShouldExposeThePublishedLayout(bool tcp)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var source = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Val").IntType().NotNull();
            t.Index("IX_items_Val").BTree("Val");
        })));
        var target = SqlSchema.Create("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(s =>
            {
                s.Table("items", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Constraint("PK_items").PrimaryKey("Id");
                    t.Column("Val").BigintType().NotNull();
                    t.Index("IX_items_Val").BTree("Val");
                });
            });
        });
        await using (var seed = await ApplyAsync(source))
        {
            await ExecuteAsync(seed, "INSERT INTO items VALUES (1, 10), (2, 20)");
            await ExecuteAsync(seed, "CREATE INDEX covering ON items(Id) INCLUDE (Val)");
        }
        await using (var migrated = await ApplyAsync(target)) { }
        await using var current = await ApplyAsync(target, SqlProvisioningMode.Verify);
        await using IDuplexConnectionListener listener = tcp
            ? TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0))
            : new InMemoryConnectionListener();
        await using var server = SqlDatabaseServer.Create(current, new SqlDatabaseServerOptions { Listener = listener });
        await server.StartAsync(timeout.Token);
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "app", Principal = "tester", EndPoint = listener.EndPoint },
            ConnectionFactory = tcp ? new TcpConnectionFactory() : ((InMemoryConnectionListener)listener).CreateFactory(),
        });

        // Act
        await using var connection = await client.ConnectAsync(timeout.Token);
        var rows = await connection.QueryAsync("SELECT Val FROM items ORDER BY Id", cancellationToken: timeout.Token);
        await connection.ExecuteAsync("INSERT INTO items VALUES (3, 3000000000)", cancellationToken: timeout.Token);

        // Assert
        rows.Select(row => row[0]).ShouldBe(new object?[] { 10L, 20L });
        (await connection.QueryAsync("SELECT Val FROM items WHERE Val = 3000000000", cancellationToken: timeout.Token))
            .ShouldHaveSingleItem()[0].ShouldBe(3000000000L);
        // The index view exposes one row per key or included column.
        (await ValuesAsync(current, indexes)).ShouldBe(["PK_items", "IX_items_Val", "covering", "covering"], ignoreOrder: true);
        const string filter = " FROM COHESION_SCHEMA.INDEXES WHERE INDEX_NAME = 'covering' ORDER BY ORDINAL_POSITION";
        (await ValuesAsync(current, "SELECT COLUMN_NAME" + filter)).ShouldBe(["Id", "Val"]);
        (await ValuesAsync(current, "SELECT DIRECTION" + filter)).ShouldBe([null, "INCLUDE"]);
        (await ValuesAsync(current, revisions)).ShouldBe([source.Compile().Hash, target.Compile().Hash]);
        (await current.OpenDatabaseAsync("app", timeout.Token)).Provisioning.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A raw decimal column without scale converges to zero scale over the wire")]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(28)]
    public async Task QueryAsync_OmittedScale_ShouldKeepOneRecordAndReportZero(int precision)
    {
        // Arrange
        var document = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "app", false, [],
            [new("items", "dbo", [new("value", DatabaseType.Decimal, true, Precision: precision)], null, [], [])], []);
        await using (var initial = await ApplyDocumentAsync(document)) { }
        await using var reopened = await ApplyDocumentAsync(document);
        await using var listener = new InMemoryConnectionListener();
        await using var server = SqlDatabaseServer.Create(reopened, new SqlDatabaseServerOptions { Listener = listener });
        await server.StartAsync(CancellationToken.None);
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "app", Principal = "tester", EndPoint = listener.EndPoint },
            ConnectionFactory = listener.CreateFactory(),
        });

        // Act
        await using var connection = await client.ConnectAsync(CancellationToken.None);
        await connection.ExecuteAsync("INSERT INTO items VALUES (1.4)", cancellationToken: CancellationToken.None);
        var metadata = await connection.QueryAsync(
            "SELECT NUMERIC_PRECISION, NUMERIC_SCALE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'items'",
            cancellationToken: CancellationToken.None);

        // Assert
        var row = metadata.ShouldHaveSingleItem();
        row["NUMERIC_PRECISION"].ShouldBe((long)precision);
        row["NUMERIC_SCALE"].ShouldBe(0L);
        (await connection.QueryAsync("SELECT value FROM items", cancellationToken: CancellationToken.None))
            .ShouldHaveSingleItem()["value"].ShouldBe(1m);
        (await ValuesAsync(reopened, revisions)).ShouldBe([document.Hash]);
    }
}
