using System;
using System.Collections.Generic;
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
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A statement whose snapshot predates a TRUNCATE or a table rewrite binds the names of the
/// catalog it plans against and reads the rows of its snapshot from the retired owner (#2315).
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed partial class SqlRetiredOwnerNameTests
{
    private const string truncate = "truncate";
    private const string rewrite = "rewrite";

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a renamed table shows the snapshot's rows under the new name")]
    [InlineData(truncate)]
    [InlineData(rewrite)]
    public async Task ExecuteAsync_RenamedTable_ShouldReadSnapshotRowsUnderNewName(string kind)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-table-name", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);
        await ChangeRowsAsync(writer, timeout.Token);

        // Act
        await ReplaceAsync(database, writer, kind, "t", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME TO u", timeout.Token);

        // Assert: a scan, an index range, a join with an untouched table and two subqueries.
        (await TextAsync(reader, "SELECT id, a, n FROM u ORDER BY id", timeout.Token)).ShouldBe(["1,10,100", "2,20,200", "3,30,300"]);
        (await TextAsync(reader, "SELECT a FROM u WHERE id BETWEEN 2 AND 3 ORDER BY id", timeout.Token)).ShouldBe(["20", "30"]);
        reader.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldNotBe("scan");
        (await TextAsync(reader, "SELECT u.a, o.label FROM u JOIN o ON o.id = u.id ORDER BY u.id", timeout.Token))
            .ShouldBe(["10,x", "20,y", "30,z"]);
        (await TextAsync(reader, "SELECT label FROM o WHERE id IN (SELECT id FROM u WHERE a >= 20) ORDER BY label", timeout.Token))
            .ShouldBe(["y", "z"]);
        (await TextAsync(reader, "SELECT o.label, (SELECT u.n FROM u WHERE u.id = o.id) FROM o ORDER BY o.id", timeout.Token))
            .ShouldBe(["x,100", "y,200", "z,300"]);
        (await TextAsync(writer, "SELECT id FROM u ORDER BY id", timeout.Token)).ShouldBe(kind == truncate ? [] : ["1", "2", "4"]);
        (await CodeAsync(reader, "SELECT id FROM t", timeout.Token)).ShouldBe("CS01014");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a renamed column shows the stored values under its new name")]
    [InlineData(truncate)]
    [InlineData(rewrite)]
    public async Task ExecuteAsync_RenamedColumn_ShouldReadStoredValuesUnderNewName(string kind)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-column-name", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await ExecAsync(writer, "CREATE INDEX t_a ON t (a)", timeout.Token);
        await ExecAsync(writer, "CREATE INDEX t_n ON t (n) WHERE n > 150", timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);
        await ChangeRowsAsync(writer, timeout.Token);

        // Act
        await ReplaceAsync(database, writer, kind, "t", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME COLUMN a TO b", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME COLUMN n TO m", timeout.Token);

        // Assert: the plain index follows the rename; the partial one names a renamed column and
        // is left out, so its predicate is answered by a scan.
        (await TextAsync(reader, "SELECT * FROM t ORDER BY id", timeout.Token)).ShouldBe(["1,10,100", "2,20,200", "3,30,300"]);
        (await TextAsync(reader, "SELECT id FROM t WHERE b BETWEEN 15 AND 35", timeout.Token)).Order().ShouldBe(["2", "3"]);
        reader.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("seek:t_a");
        (await TextAsync(reader, "SELECT id FROM t WHERE m > 150", timeout.Token)).Order().ShouldBe(["2", "3"]);
        reader.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("scan");
        (await TextAsync(reader, "SELECT b FROM (SELECT b FROM t WHERE id < 3) AS s ORDER BY b", timeout.Token)).ShouldBe(["10", "20"]);
        (await CodeAsync(reader, "SELECT a FROM t", timeout.Token)).ShouldBe("CS01015");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a name another table took means that table")]
    [InlineData(truncate)]
    [InlineData(rewrite)]
    public async Task ExecuteAsync_ReusedName_ShouldMeanTheNewTable(string kind)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-reused-name", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);

        // Act
        await ReplaceAsync(database, writer, kind, "t", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME TO u", timeout.Token);
        await ExecAsync(writer, "CREATE TABLE t (id INT PRIMARY KEY, z TEXT)", timeout.Token);
        await ExecAsync(writer, "INSERT INTO t VALUES (7, 'new')", timeout.Token);

        // Assert
        (await TextAsync(reader, "SELECT * FROM t", timeout.Token)).ShouldBeEmpty();
        (await TextAsync(reader, "SELECT id FROM u ORDER BY id", timeout.Token)).ShouldBe(["1", "2", "3"]);
        (await TextAsync(reader, "SELECT u.id FROM u LEFT JOIN t ON t.id = u.id WHERE t.id IS NULL ORDER BY u.id", timeout.Token))
            .ShouldBe(["1", "2", "3"]);
        (await TextAsync(writer, "SELECT * FROM t", timeout.Token)).ShouldBe(["7,new"]);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a view and a function with the new text find the snapshot's rows")]
    [InlineData(truncate)]
    [InlineData(rewrite)]
    public async Task ExecuteAsync_ViewAndFunctionWithNewText_ShouldReadSnapshotRows(string kind)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-view-function", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);
        await ChangeRowsAsync(writer, timeout.Token);

        // Act
        await ReplaceAsync(database, writer, kind, "t", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME TO u", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE u RENAME COLUMN a TO b", timeout.Token);
        await ExecAsync(writer, "CREATE VIEW v AS SELECT id, b FROM u", timeout.Token);
        await ExecAsync(writer, "CREATE VIEW vv AS SELECT v.b, o.label FROM v JOIN o ON o.id = v.id", timeout.Token);
        await ExecAsync(writer, "CREATE FUNCTION b_of(p INT) RETURNS INT RETURN (SELECT b FROM u WHERE id = p)", timeout.Token);

        // Assert
        (await TextAsync(reader, "SELECT * FROM v ORDER BY id", timeout.Token)).ShouldBe(["1,10", "2,20", "3,30"]);
        (await TextAsync(reader, "SELECT * FROM vv ORDER BY b", timeout.Token)).ShouldBe(["10,x", "20,y", "30,z"]);
        (await TextAsync(reader, "SELECT b_of(3), b_of(4)", timeout.Token)).ShouldBe(["30,"]);
        (await TextAsync(reader, "SELECT o.label FROM o WHERE b_of(o.id) = 20", timeout.Token)).ShouldBe(["y"]);
        (await TextAsync(writer, "SELECT b_of(4)", timeout.Token)).ShouldBe([kind == truncate ? "" : "40"]);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a view whose table is renamed through its virtual column keeps the snapshot's rows")]
    public async Task ExecuteAsync_ViewOverRenamedVirtualTable_ShouldReadSnapshotRows()
    {
        // Arrange: a table with a virtual column may be renamed while a view reads it.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-virtual-view", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await ExecAsync(writer, "CREATE TABLE t (id INT PRIMARY KEY, a INT, d INT GENERATED ALWAYS AS (a * 2) VIRTUAL)", timeout.Token);
        await ExecAsync(writer, "INSERT INTO t (id, a) VALUES (1,10),(2,20),(3,30)", timeout.Token);
        await ExecAsync(writer, "CREATE VIEW v AS SELECT id, d FROM t", timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);

        // Act
        await ExecAsync(writer, "TRUNCATE t", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME TO u", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE u RENAME COLUMN a TO b", timeout.Token);

        // Assert
        (await TextAsync(reader, "SELECT * FROM v ORDER BY id", timeout.Token)).ShouldBe(["1,20", "2,40", "3,60"]);
        (await TextAsync(reader, "SELECT id, b, d FROM u ORDER BY id", timeout.Token)).ShouldBe(["1,10,20", "2,20,40", "3,30,60"]);
        (await TextAsync(writer, "SELECT * FROM v", timeout.Token)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a write under the new name refuses the retained owner")]
    [InlineData("INSERT INTO u VALUES (9, 90, 900)")]
    [InlineData("UPDATE u SET a = 0")]
    [InlineData("DELETE FROM u")]
    public async Task ExecuteAsync_WriteUnderNewName_ShouldRefuseBeforeAnyMutation(string sql)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("retired-name-write", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);
        await ExecAsync(writer, "TRUNCATE t", timeout.Token);
        await ExecAsync(writer, "ALTER TABLE t RENAME TO u", timeout.Token);
        await ExecAsync(writer, "INSERT INTO u VALUES (5, 50, 500)", timeout.Token);

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(() => ExecAsync(reader, sql, timeout.Token));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04006");
        (await TextAsync(writer, "SELECT * FROM u", timeout.Token)).ShouldBe(["5,50,500"]);
        await snapshot.RollbackAsync(timeout.Token);
        await ExecAsync(reader, sql, timeout.Token);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: an auto-commit statement whose snapshot is older binds the new name")]
    public async Task ExecuteAsync_AutoCommitOlderSnapshot_ShouldReadRowsUnderNewName()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var engine = SqlDatabaseEngine.Create("retired-autocommit", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(writer, timeout.Token);
        SqlQueryExecutor.BeforePlan = request =>
        {
            if (request.Statement.SqlExpression.CommandType != SqlQueryCommandType.Select || entered.IsSet) { return; }
            entered.Set();
            release.Wait(timeout.Token);
        };
        var query = DedicatedTestTask.Run(() => TextAsync(reader, "SELECT id, b FROM u ORDER BY id", timeout.Token), timeout.Token);
        try
        {
            entered.Wait(timeout.Token);

            // Act: the statement's snapshot was taken before both changes; it binds after them.
            await ExecAsync(writer, "TRUNCATE t", timeout.Token);
            await ExecAsync(writer, "ALTER TABLE t RENAME TO u", timeout.Token);
            await ExecAsync(writer, "ALTER TABLE u RENAME COLUMN a TO b", timeout.Token);
        }
        finally { release.Set(); SqlQueryExecutor.BeforePlan = null; }

        // Assert
        (await query).ShouldBe(["1,10", "2,20", "3,30"]);
        (await TextAsync(reader, "SELECT id FROM u", timeout.Token)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Retired owner names: a client transaction over the wire reads its rows under the new names")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_WireTransaction_ShouldReadRowsUnderNewNames(bool tcp)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var engine = SqlDatabaseEngine.Create("retired-wire", new());
        _ = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using IDuplexConnectionListener listener = tcp
            ? TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0))
            : new InMemoryConnectionListener();
        await using var server = SqlDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(timeout.Token);
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "db", EndPoint = listener.EndPoint },
            ConnectionFactory = tcp ? new TcpConnectionFactory() : ((InMemoryConnectionListener)listener).CreateFactory(),
        });
        await using var writer = await client.ConnectAsync(timeout.Token);
        await writer.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, a INT)", cancellationToken: timeout.Token);
        await writer.ExecuteAsync("INSERT INTO t VALUES (1,10),(2,20)", cancellationToken: timeout.Token);
        await using var reader = await client.ConnectAsync(timeout.Token);
        await reader.ExecuteAsync("BEGIN", cancellationToken: timeout.Token);
        _ = await reader.QueryAsync("SELECT id FROM t", cancellationToken: timeout.Token);

        // Act
        await writer.ExecuteAsync("TRUNCATE t", cancellationToken: timeout.Token);
        await writer.ExecuteAsync("ALTER TABLE t RENAME TO u", cancellationToken: timeout.Token);
        await writer.ExecuteAsync("ALTER TABLE u RENAME COLUMN a TO b", cancellationToken: timeout.Token);

        // Assert
        (await reader.QueryAsync("SELECT id, b FROM u ORDER BY id", cancellationToken: timeout.Token))
            .Select(row => $"{row[0]},{row[1]}").ShouldBe(["1,10", "2,20"]);
        (await writer.QueryAsync("SELECT * FROM u", cancellationToken: timeout.Token)).ShouldBeEmpty();
        var failure = await Should.ThrowAsync<SqlClientException>(async () => await reader.QueryAsync("SELECT a FROM u", cancellationToken: timeout.Token));
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS01015");
        await reader.ExecuteAsync("ROLLBACK", cancellationToken: timeout.Token);
    }

    private static async Task SeedAsync(SqlDatabaseSession writer, CancellationToken cancellationToken)
    {
        await ExecAsync(writer, "CREATE TABLE t (id INT PRIMARY KEY, a INT, n INT)", cancellationToken);
        await ExecAsync(writer, "INSERT INTO t VALUES (1,10,100),(2,20,200),(3,30,300)", cancellationToken);
        await ExecAsync(writer, "CREATE TABLE o (id INT PRIMARY KEY, label TEXT)", cancellationToken);
        await ExecAsync(writer, "INSERT INTO o VALUES (1,'x'),(2,'y'),(3,'z')", cancellationToken);
    }

    // A rewrite copies only the live versions, so a row deleted after the snapshot is in the
    // retired owner alone, and a row inserted after it is invisible to the snapshot.
    private static async Task ChangeRowsAsync(SqlDatabaseSession writer, CancellationToken cancellationToken)
    {
        await ExecAsync(writer, "DELETE FROM t WHERE id = 3", cancellationToken);
        await ExecAsync(writer, "INSERT INTO t VALUES (4,40,400)", cancellationToken);
    }

    private static async Task ReplaceAsync(SqlDatabase database, SqlDatabaseSession writer, string kind, string table, CancellationToken cancellationToken)
    {
        if (kind == truncate) { await ExecAsync(writer, $"TRUNCATE {table}", cancellationToken); }
        else { await database.RewriteTableAsync("dbo", table, cancellationToken); }
    }

    private static async Task ExecAsync(SqlDatabaseSession session, string sql, CancellationToken cancellationToken)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
        result.Status.ShouldBe(DatabaseResultStatus.Success, sql);
    }

    private static async Task<List<string>> TextAsync(SqlDatabaseSession session, string sql, CancellationToken cancellationToken)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync(cancellationToken))
        {
            rows.Add(string.Join(",", Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
        }
        return rows;
    }

    private static async Task<string?> CodeAsync(SqlDatabaseSession session, string sql, CancellationToken cancellationToken)
    {
        try
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
            if (result is DatabaseResultSet rows)
            {
                await using (rows)
                {
                    await foreach (var _ in rows.GetRowsAsync(cancellationToken)) { }
                }
            }
            return result.Diagnostics.FirstOrDefault()?.Code;
        }
        catch (DatabaseException failure)
        {
            return failure.Diagnostics.FirstOrDefault()?.Code;
        }
    }
}
