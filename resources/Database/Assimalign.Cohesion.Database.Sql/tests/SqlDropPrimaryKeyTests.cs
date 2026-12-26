using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// ALTER TABLE DROP CONSTRAINT on a primary key (#2266).
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed partial class SqlDropPrimaryKeyTests
{
    private const string columnKey = "PrimaryKey_t_id_0";

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: the key and its index go and the columns stay NOT NULL")]
    [InlineData("CREATE TABLE t (id INT PRIMARY KEY, b INT, a INT)", columnKey, "id")]
    [InlineData("CREATE TABLE t (id INT, b INT, a INT, CONSTRAINT pk PRIMARY KEY (id, b))", "pk", "id,b")]
    public async Task DropConstraint_Key_ShouldDropKeyAndKeepNotNull(string create, string key, string columns)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-key", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecAsync(session, create, token);
        await ExecAsync(session, "INSERT INTO t VALUES (1, 10, 100), (2, 20, 200)", token);
        await ExecAsync(session, "CREATE TABLE n (id INT NOT NULL, b INT NOT NULL, a INT)", token);
        string? notNull = await CodeAsync(session, "INSERT INTO n VALUES (NULL, NULL, 1)", token);
        Keys(database).ShouldBe([$"{key}:{columns}"]);

        // Act
        await ExecAsync(session, $"ALTER TABLE t DROP CONSTRAINT {key}", token);

        // Assert
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        table.PrimaryKeyColumns.ShouldBeEmpty();
        Keys(database).ShouldBeEmpty();
        database.Catalog.GetIndexes(table.ObjectId).ShouldBeEmpty();
        await ExecAsync(session, "INSERT INTO t VALUES (1, 10, 101)", token);
        (await TextAsync(session, "SELECT id, b, a FROM t ORDER BY a", token)).ShouldBe(["1,10,100", "1,10,101", "2,20,200"]);
        notNull.ShouldNotBeNull();
        (await CodeAsync(session, "INSERT INTO t VALUES (NULL, 30, 300)", token)).ShouldBe(notNull);
        (await CodeAsync(session, "INSERT INTO t VALUES (3, NULL, 300)", token)).ShouldBe(columns == "id" ? null : notNull);
        await ExecAsync(session, "ALTER TABLE t ALTER COLUMN id DROP NOT NULL", token);
        await ExecAsync(session, "INSERT INTO t VALUES (NULL, 40, 400)", token);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: after reopen the table has no key and its columns stay NOT NULL")]
    public async Task DropConstraint_Key_ShouldSurviveReopen()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        string root = Path.Combine(Path.GetTempPath(), "drop-key-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var engine = SqlDatabaseEngine.Create("write", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("db", token);
                await using var session = await database.CreateSessionAsync(token);
                await ExecAsync(session, "CREATE TABLE t (id INT, b INT, a INT, CONSTRAINT pk PRIMARY KEY (id, b))", token);
                await ExecAsync(session, "INSERT INTO t VALUES (1, 10, 100), (2, 20, 200)", token);

                // Act
                await ExecAsync(session, "ALTER TABLE t DROP CONSTRAINT pk", token);
            }

            // Assert
            await using var reopened = SqlDatabaseEngine.Create("read", new() { RootPath = root });
            var current = await reopened.OpenDatabaseAsync("db", token);
            await using var reader = await current.CreateSessionAsync(token);
            current.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
            table.PrimaryKeyColumns.ShouldBeEmpty();
            current.Catalog.GetIndexes(table.ObjectId).ShouldBeEmpty();
            current.Catalog.GetIndexRegistrations().ShouldBeEmpty();
            table.Columns.Select(column => $"{column.Name}:{column.IsNullable}").ShouldBe(["id:False", "b:False", "a:True"]);
            (await CodeAsync(reader, "INSERT INTO t VALUES (NULL, 30, 300)", token)).ShouldNotBeNull();
            (await CodeAsync(reader, "INSERT INTO t VALUES (3, NULL, 300)", token)).ShouldNotBeNull();
            await ExecAsync(reader, "INSERT INTO t VALUES (1, 10, 101)", token);
            (await TextAsync(reader, "SELECT id, b, a FROM t ORDER BY a", token)).ShouldBe(["1,10,100", "1,10,101", "2,20,200"]);
        }
        finally
        {
            if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: a declared script drops the key once and records the statement")]
    public async Task DropConstraint_KeyInScript_ShouldRecordStatementOnce()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        string root = Path.Combine(Path.GetTempPath(), "drop-key-" + Guid.NewGuid().ToString("N"));
        SqlDatabaseEngineBuilder Builder()
        {
            var builder = SqlDatabaseEngine.CreateBuilder("drop-key-script");
            builder.Options.RootPath = root;
            return builder.AddDatabase("db", database => database.Script("001-key",
                $"CREATE TABLE t (id INT PRIMARY KEY, a INT); INSERT INTO t VALUES (1, 10); ALTER TABLE t DROP CONSTRAINT {columnKey};"));
        }
        try
        {
            // Act
            await using (var first = await Builder().BuildAsync(token)) { }
            await using var reopened = await Builder().BuildAsync(token);

            // Assert
            var database = await reopened.OpenDatabaseAsync("db", token);
            database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
            table.PrimaryKeyColumns.ShouldBeEmpty();
            database.Catalog.GetIndexes(table.ObjectId).ShouldBeEmpty();
            database.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(3);
            await using var session = await database.CreateSessionAsync(token);
            (await TextAsync(session, "SELECT id, a FROM t", token)).ShouldBe(["1,10"]);
        }
        finally
        {
            if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: a foreign key on the key refuses the drop and is named")]
    [InlineData("CREATE TABLE c (id INT PRIMARY KEY, pid INT, CONSTRAINT fk FOREIGN KEY (pid) REFERENCES t (id))", "fk", "dbo.c")]
    [InlineData("CREATE TABLE c (id INT PRIMARY KEY, pid INT CONSTRAINT fk REFERENCES t (id))", "fk", "dbo.c")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT self_fk FOREIGN KEY (a) REFERENCES t (id)", "self_fk", "dbo.t")]
    public async Task DropConstraint_ReferencedKey_ShouldRefuseNamingForeignKey(string reference, string foreignKey, string child)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-key-fk", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecAsync(session, "CREATE TABLE t (id INT PRIMARY KEY, a INT)", token);
        await ExecAsync(session, reference, token);

        // Act
        var failure = await FailureAsync(session, $"ALTER TABLE t DROP CONSTRAINT {columnKey}", token);

        // Assert
        failure.Code.ShouldBe("CS03056");
        failure.Message.ShouldBe($"'{columnKey}' on table 'dbo.t' cannot be dropped because foreign key '{foreignKey}' on table '{child}' references its columns.");
        Keys(database).ShouldBe([$"{columnKey}:id"]);
        (await CodeAsync(session, "INSERT INTO t VALUES (1, NULL), (1, NULL)", token)).ShouldNotBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: a unique index a foreign key uses refuses with the same text")]
    [InlineData("DROP INDEX uq ON t")]
    [InlineData("ALTER TABLE t DROP CONSTRAINT uq")]
    public async Task DropUniqueIndex_Referenced_ShouldNameForeignKey(string sql)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-unique-fk", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecAsync(session, "CREATE TABLE t (id INT PRIMARY KEY, a INT, CONSTRAINT uq UNIQUE (a))", token);
        await ExecAsync(session, "CREATE TABLE c (id INT PRIMARY KEY, pa INT, CONSTRAINT fk_a FOREIGN KEY (pa) REFERENCES t (a))", token);

        // Act
        var failure = await FailureAsync(session, sql, token);

        // Assert
        failure.Code.ShouldBe("CS03056");
        failure.Message.ShouldBe("'uq' on table 'dbo.t' cannot be dropped because foreign key 'fk_a' on table 'dbo.c' references its columns.");
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: DROP INDEX on the key's index stays refused and names DROP CONSTRAINT")]
    public async Task DropIndex_KeyIndex_ShouldNameDropConstraint()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-key-index", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecAsync(session, "CREATE TABLE t (id INT PRIMARY KEY, a INT)", token);

        // Act
        var failure = await FailureAsync(session, $"DROP INDEX {columnKey} ON t", token);

        // Assert
        failure.Code.ShouldBe("CS03056");
        failure.Message.ShouldBe($"Index '{columnKey}' is the primary key of table 'dbo.t'. Drop the key with ALTER TABLE dbo.t DROP CONSTRAINT {columnKey}.");
        Keys(database).ShouldBe([$"{columnKey}:id"]);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: a new key can be added afterwards")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT pk PRIMARY KEY (a)", "pk:a")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT pk PRIMARY KEY (id)", "pk:id")]
    [InlineData("ALTER TABLE t ADD PRIMARY KEY (a, id)", "PrimaryKey_t_a_id_0:a,id")]
    public async Task AddConstraint_AfterDrop_ShouldPublishNewKey(string add, string key)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-key-add", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecAsync(session, "CREATE TABLE t (id INT, a INT, b INT, CONSTRAINT pk PRIMARY KEY (id))", token);
        await ExecAsync(session, "INSERT INTO t VALUES (1, 10, 1), (2, 20, 2)", token);
        await ExecAsync(session, "ALTER TABLE t DROP CONSTRAINT pk", token);

        // Act
        await ExecAsync(session, add, token);

        // Assert
        Keys(database).ShouldBe([key]);
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        table.Columns.Select(column => $"{column.Name}:{column.IsNullable}").ShouldBe(["id:False", "a:" + !key.Contains('a'), "b:True"]);
        string duplicate = key.EndsWith(":id", StringComparison.Ordinal) ? "INSERT INTO t VALUES (1, 30, 3)" : "INSERT INTO t VALUES (3, 10, 3)";
        if (key.Contains(','))
        {
            duplicate = "INSERT INTO t VALUES (1, 10, 3)";
        }
        (await CodeAsync(session, duplicate, token)).ShouldNotBeNull();
        (await TextAsync(session, "SELECT id, a FROM t ORDER BY id", token)).ShouldBe(["1,10", "2,20"]);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: an older snapshot planned through the key reads its rows")]
    public async Task DropConstraint_OlderSnapshot_ShouldReadSnapshotRows()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-key-snapshot", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await using var reader = await database.CreateSessionAsync(token);
        await ExecAsync(writer, "CREATE TABLE t (id INT PRIMARY KEY, a INT)", token);
        await ExecAsync(writer, "INSERT INTO t VALUES (1, 10), (2, 20), (3, 30), (4, 40)", token);
        await ExecAsync(reader, "BEGIN", token);
        (await TextAsync(reader, "SELECT count(*) FROM t", token)).ShouldBe(["4"]);
        await ExecAsync(writer, "DELETE FROM t WHERE id = 2", token);
        await ExecAsync(writer, "UPDATE t SET a = 99 WHERE id = 3", token);
        await ExecAsync(writer, "INSERT INTO t VALUES (2, 21)", token);
        const string sql = "SELECT id, a FROM t WHERE id BETWEEN 2 AND 3";
        (await TextAsync(reader, sql, token)).Order().ShouldBe(["2,20", "3,30"]);
        reader.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldNotBe("scan");
        int drops = 0;
        SqlQueryExecutor.AfterPlan = (request, _) =>
        {
            if (request.Statement.SqlExpression.Text != sql || drops++ != 0) { return; }
            writer.ExecuteAsync($"ALTER TABLE t DROP CONSTRAINT {columnKey}", cancellationToken: token).GetAwaiter().GetResult()
                .Status.ShouldBe(DatabaseResultStatus.Success);
        };

        // Act
        List<string> first;
        try
        {
            first = await Task.Run(() => TextAsync(reader, sql, token), token);
        }
        finally
        {
            SqlQueryExecutor.AfterPlan = null;
        }

        // Assert
        drops.ShouldBeGreaterThan(0);
        reader.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("scan");
        Keys(database).ShouldBeEmpty();
        first.Order().ShouldBe(["2,20", "3,30"]);
        (await TextAsync(reader, sql, token)).Order().ShouldBe(["2,20", "3,30"]);
        reader.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("scan");
        await ExecAsync(reader, "COMMIT", token);
        (await TextAsync(reader, sql, token)).Order().ShouldBe(["2,21", "3,99"]);
    }

    private static List<string> Keys(SqlDatabase database)
    {
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        return [.. database.Catalog.GetIndexes(table.ObjectId).Where(index => index.IsPrimaryKey)
            .Select(index => $"{index.Name}:{string.Join(",", index.ColumnNames)}")];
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
        var failure = await FailureAsync(session, sql, cancellationToken, allowSuccess: true);
        return failure.Code;
    }

    private static async Task<(string? Code, string? Message)> FailureAsync(SqlDatabaseSession session, string sql,
        CancellationToken cancellationToken, bool allowSuccess = false)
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
            var diagnostic = result.Diagnostics.FirstOrDefault();
            if (!allowSuccess) { diagnostic.ShouldNotBeNull(sql); }
            return (diagnostic?.Code, diagnostic?.Message);
        }
        catch (DatabaseException failure)
        {
            var diagnostic = failure.Diagnostics.FirstOrDefault();
            return (diagnostic?.Code, diagnostic?.Message ?? failure.Message);
        }
    }
}
