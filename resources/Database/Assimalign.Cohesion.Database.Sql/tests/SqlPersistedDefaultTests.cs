using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Schema;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlPersistedDefaultTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cohesion-defaults", Guid.NewGuid().ToString("N"));

    [Theory(DisplayName = "Cohesion Test [Sql] - A changed application result refuses only assignments of the stored DEFAULT")]
    [InlineData("COALESCE(score(7), 1)")]
    [InlineData("score(COALESCE(score(7), 1))")]
    [InlineData("COALESCE(LEAST(score(7), score(5)), 1)")]
    [InlineData("COALESCE(CASE WHEN TRUE THEN score(7) ELSE score(2) END, 1)")]
    [InlineData("GREATEST(score(7), 1)")]
    [InlineData("LEAST(score(7), 1)")]
    [InlineData("CASE WHEN TRUE THEN score(7) ELSE 1 END")]
    [InlineData("ARRAY[score(7), 1]", "INT[]")]
    [InlineData("ARRAY[score(7)]", "INT[]", "UUID")]
    [InlineData("score(7)", "INT", "UUID")]
    [InlineData("score(7) & 1")]
    [InlineData("-score(7)")]
    [InlineData("CAST(score(7) AS INT)", "INT", "UUID")]
    [InlineData("score(7) + 1")]
    [InlineData("score(7) < 10", "BOOLEAN")]
    [InlineData("score(7) IS TRUE", "BOOLEAN", "TEXT", true)]
    [InlineData("CASE WHEN score(7) THEN 1 ELSE 0 END", "INT", "TEXT", true)]
    [InlineData("NOT score(7)", "BOOLEAN", "TEXT", true)]
    [InlineData("ABS(score(7))")]
    public async Task Open_ChangedFunctionResult_ShouldDeferMismatchUntilAssignment(string expression, string type = "INT",
        string result = "TEXT", bool predicate = false)
    {
        // Arrange
        var original = Builder();
        original.Functions.Add(predicate
            ? SqlScalarFunction.Create("score", static (int n) => n > 0, SqlFunctionVolatility.Immutable)
            : SqlScalarFunction.Create("score", static (int n) => n, SqlFunctionVolatility.Immutable));
        string stored = await StoreAsync(original, expression, type);
        var changed = Builder();
        changed.Functions.Add(result == "TEXT"
            ? SqlScalarFunction.Create("score", static (int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture), SqlFunctionVolatility.Immutable)
            : SqlScalarFunction.Create("score", static (int _) => Guid.Empty, SqlFunctionVolatility.Immutable));

        // Act / Assert
        await VerifyRepairAsync(changed, stored, type, "CS01009", "score(INTEGER)", $"registers returning {result}", "DEFAULT needs");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Missing DEFAULT calls keep the recorded signature and allow repair")]
    [InlineData("score(7)", null, "missing")]
    [InlineData("score(7)", null, "other overload")]
    [InlineData("score(7)", null, "aggregate")]
    [InlineData("ABS(score(7))", null, "aggregate")]
    [InlineData("f(7)", "CREATE FUNCTION f(x INT) RETURNS INT IMMUTABLE RETURN score(x)", "missing")]
    [InlineData("CAST(7 AS amount)", "CREATE DOMAIN amount AS INT CHECK (score(VALUE) > 0)", "missing")]
    [InlineData("JSON_VALUE('7', '$' RETURNING amount)", "CREATE DOMAIN amount AS INT CHECK (score(VALUE) > 0)", "missing")]
    public async Task Open_MissingFunction_ShouldDeferCallAndAllowRepair(string expression, string? setup, string registration)
    {
        // Arrange
        var original = Builder();
        original.Functions.Add(SqlScalarFunction.Create("score", static (int n) => n, SqlFunctionVolatility.Immutable));
        string stored = await StoreAsync(original, expression, "INT", setup);
        var changed = Builder();
        if (registration == "other overload")
        {
            changed.Functions.Add(SqlScalarFunction.Create("score", static (long n) => n, SqlFunctionVolatility.Immutable));
        }
        else if (registration == "aggregate")
        {
            changed.Functions.Add(SqlAggregateFunction.Create<long, int, long>("score",
                static () => 0L, static (long count, int _) => count + 1, static (long count) => count));
        }

        // Act / Assert
        await VerifyRepairAsync(changed, stored, "INT", "CS01009", "score",
            registration == "aggregate" ? "registers as an aggregate" : setup is null ? "does not register" : "does not exist");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A removed or changed application domain in a DEFAULT can be repaired")]
    [InlineData("CAST(7 AS amount)", false, "CAST target")]
    [InlineData("JSON_VALUE('7', '$' RETURNING amount)", false, "RETURNING")]
    [InlineData("COALESCE(CAST(7 AS amount), 1)", true, "TEXT and INTEGER")]
    [InlineData("COALESCE(CAST(7 AS amount), 1) + fixed_score(1)", true, "TEXT and INTEGER")]
    [InlineData("COALESCE(CAST(fixed_score(7) AS amount), 1)", true, "TEXT and INTEGER")]
    [InlineData("COALESCE(fixed_score(7), CAST(7 AS amount))", true, "INTEGER and TEXT")]
    [InlineData("(CAST(7 AS amount) & 1) + fixed_score(1)", true, "Operator &")]
    [InlineData("CASE WHEN fixed_score(1) = 1 THEN CAST(7 AS amount) ELSE 2 END", true, "INTEGER and TEXT")]
    [InlineData("COALESCE(JSON_VALUE('7', '$' RETURNING amount), 1)", true, "TEXT and INTEGER")]
    public async Task Open_ChangedDomain_ShouldDeferBindingErrorUntilAssignment(string expression, bool replace, string reason)
    {
        // Arrange
        var original = Builder();
        var stable = SqlScalarFunction.Create("fixed_score", static (int n) => n, SqlFunctionVolatility.Immutable);
        original.Functions.Add(stable);
        original.Types.Add(SqlType.CreateDomain("amount", SqlType.Integer));
        string stored = await StoreAsync(original, expression, "INT");
        var changed = Builder();
        changed.Functions.Add(stable);
        if (replace) { changed.Types.Add(SqlType.CreateDomain("amount", SqlType.Text)); }

        // Act / Assert
        await VerifyRepairAsync(changed, stored, "INT", "CS01111", reason);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An unavailable overload in a stored DEFAULT still refuses its assignment")]
    public async Task Open_ChangedArgumentDomain_ShouldDeferUnavailableOverload()
    {
        // Arrange
        var original = Builder();
        original.Types.Add(SqlType.CreateDomain("amount", SqlType.Integer));
        string stored = await StoreAsync(original, "ABS(CAST(7 AS amount))", "INT");
        var changed = Builder();
        changed.Types.Add(SqlType.CreateDomain("amount", SqlType.Text));

        // Act / Assert
        await VerifyRepairAsync(changed, stored, "INT", "CS01009", "ABS", "no overload");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A dropped JSON RETURNING type leaves the table readable and its DEFAULT repairable")]
    [InlineData("CREATE DOMAIN amount AS INT", "JSON_VALUE('7', '$' RETURNING amount)", "DROP DOMAIN amount", "INT", "type 'amount'")]
    [InlineData("CREATE DOMAIN doc AS JSON", "JSON_QUERY('[7]', '$' RETURNING doc)", "DROP DOMAIN doc", "JSON", "type 'doc'")]
    [InlineData("CREATE TYPE mood AS ENUM ('red', 'blue')", "JSON_VALUE('\"red\"', '$' RETURNING mood)", "DROP TYPE mood", "TEXT", "type 'mood'")]
    [InlineData("CREATE DOMAIN amount AS INT", "COALESCE(JSON_VALUE('7', '$' RETURNING amount), 1)",
        "DROP DOMAIN amount; CREATE DOMAIN amount AS TEXT", "INT", "TEXT and INTEGER")]
    public async Task Open_DroppedReturningType_ShouldDeferBindingErrorUntilAssignment(string setup, string expression,
        string change, string type, string reason)
    {
        // Arrange
        string stored = await StoreAsync(Builder(), expression, type, setup, change);

        // Act / Assert
        await VerifyRepairAsync(Builder(), stored, type, "CS01111", reason);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Old rows keep the value frozen by ADD COLUMN when the insert DEFAULT fails to bind")]
    [InlineData("COALESCE(score(7), 1)", "CS01009", "registers returning TEXT")]
    [InlineData("CAST(7 AS amount)", "CS01111", "CAST target")]
    public async Task Open_UnboundAddedDefault_ShouldPreserveFrozenValue(string expression, string code, string reason)
    {
        // Arrange
        var original = Builder();
        original.Types.Add(SqlType.CreateDomain("amount", SqlType.Integer));
        original.Functions.Add(SqlScalarFunction.Create("score", static (int n) => n, SqlFunctionVolatility.Immutable));
        string stored;
        await using (var engine = await original.BuildAsync(CancellationToken.None))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, "CREATE TABLE items(id INT)");
            await ExecuteAsync(session, "INSERT INTO items VALUES (1)");
            await ExecuteAsync(session, $"ALTER TABLE items ADD COLUMN qty INT DEFAULT ({expression})");
            database.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
            stored = table.Columns[1].DefaultLiteral.ShouldNotBeNull();
        }
        var changed = Builder();
        changed.Functions.Add(SqlScalarFunction.Create("score", static (int _) => "bad", SqlFunctionVolatility.Immutable));

        // Act / Assert
        await VerifyRepairAsync(changed, stored, "INT", code, reason);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Every DEFAULT assignment raises the same failure until DROP DEFAULT")]
    [InlineData(true, "CS01009")]
    [InlineData(false, "CS01111")]
    public async Task ExecuteAsync_UnboundDefault_ShouldRefuseAllAssignmentsUntilDropped(bool function, string code)
    {
        // Arrange
        var original = Builder();
        original.Types.Add(SqlType.CreateDomain("amount", SqlType.Integer));
        original.Functions.Add(SqlScalarFunction.Create("score", static (int n) => n, SqlFunctionVolatility.Immutable));
        string stored = await StoreAsync(original, function ? "COALESCE(score(7), 1)" : "CAST(7 AS amount)", "INT",
            "CREATE TABLE parent(k INT PRIMARY KEY); INSERT INTO parent VALUES(7); CREATE TABLE src(k INT); INSERT INTO src VALUES(1), (3)",
            references: "REFERENCES parent(k) ON DELETE SET DEFAULT ON UPDATE SET DEFAULT");
        var changed = Builder();
        changed.Functions.Add(SqlScalarFunction.Create("score", static (int _) => "bad", SqlFunctionVolatility.Immutable));

        // Act / Assert
        await using (var engine = await changed.BuildAsync(CancellationToken.None))
        {
            var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, "UPDATE items SET qty = DEFAULT WHERE id = 99");
            await ExecuteAsync(session, "INSERT INTO items(id) SELECT k FROM src WHERE k = 99");
            await ExecuteAsync(session, "INSERT INTO items VALUES (1, 7) ON CONFLICT(id) DO NOTHING");
            string? message = null;
            foreach (string sql in new[]
            {
                "INSERT INTO items(id) VALUES (2)",
                "INSERT INTO items DEFAULT VALUES",
                "INSERT INTO items VALUES (2, DEFAULT)",
                "INSERT INTO items(id) SELECT k FROM src WHERE k = 3",
                "UPDATE items SET qty = DEFAULT",
                "UPDATE items SET qty = DEFAULT FROM src WHERE items.id = src.k",
                "INSERT INTO items(id) VALUES (2) ON CONFLICT(id) DO NOTHING",
                "INSERT INTO items VALUES (1, 7) ON CONFLICT(id) DO UPDATE SET qty = DEFAULT",
                "MERGE INTO items USING src ON items.id = src.k WHEN NOT MATCHED THEN INSERT (id) VALUES (src.k)",
                "MERGE INTO items USING src ON items.id = src.k WHEN NOT MATCHED THEN INSERT DEFAULT VALUES",
                "MERGE INTO items USING src ON items.id = src.k WHEN MATCHED THEN UPDATE SET qty = DEFAULT",
                "DELETE FROM parent WHERE k = 7",
                "UPDATE parent SET k = 8 WHERE k = 7",
            })
            {
                var failure = await RefuseAsync(session, sql, code, stored);
                message ??= failure.Message;
                failure.Message.ShouldBe(message, sql);
            }
            (await RowsAsync(session, "SELECT id, qty FROM items")).ShouldBe([[1, 7]]);
            await ExecuteAsync(session, "ALTER TABLE items ALTER COLUMN qty DROP DEFAULT");
        }

        await using var reopened = await Builder().BuildAsync(CancellationToken.None);
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(reader, "INSERT INTO items(id) VALUES(2)");
        (await RowsAsync(reader, "SELECT qty FROM items WHERE id = 2")).ShouldBe([[null]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A declaring engine checks a changed result in a stored DEFAULT")]
    public async Task BuildAsync_ChangedDefaultFunctionResult_ShouldReportUnresolvedCall()
    {
        // Arrange
        var original = Builder();
        original.Functions.Add(SqlScalarFunction.Create("score", static (int n) => n, SqlFunctionVolatility.Immutable));
        await StoreAsync(original, "COALESCE(score(7), 1)", "INT");
        var changed = Builder();
        changed.Functions.Add(SqlScalarFunction.Create("score", static (int _) => "bad", SqlFunctionVolatility.Immutable));
        changed.AddDatabase("db");

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await changed.BuildAsync(CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS01009");
        failure.Message.ShouldContain("score(INTEGER)", Case.Sensitive);
        failure.Message.ShouldContain("registers returning TEXT", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A parseable stored DEFAULT with invalid binding metadata can be replaced")]
    [InlineData("n", "Unknown column")]
    [InlineData("DATE '2025-01-01'", "Date")]
    [InlineData("ABS(1)", "identity")]
    [InlineData("7", "identities do not match", true)]
    [InlineData("nextval(1)", "Sequence catalog metadata")]
    [InlineData("'bad'", "cannot be stored")]
    public async Task Open_InvalidStoredDefault_ShouldAllowReplacement(string expression, string reason, bool extraCall = false)
    {
        // Arrange
        await using (var engine = await Builder().BuildAsync(CancellationToken.None))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, "CREATE TABLE items(id INT, qty INT)");
            await ExecuteAsync(session, "INSERT INTO items VALUES (1, 7)");
            database.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
            var replacement = new SqlCatalogTable(table.ObjectId, table.Schema, table.Name,
                [table.Columns[0], new SqlCatalogColumn("qty", table.Columns[1].Type, defaultLiteral: expression,
                    defaultFunctionCalls: extraCall ? ["F:\"ABS\"(4)"] : [])],
                table.PrimaryKeyColumns, table.Owner, table.OwningSchema, table.Constraints);
            await database.Catalog.PublishTableAsync(replacement, [], database.Catalog.GetIndexRegistrations(), replaceExisting: true);
        }

        // Act / Assert
        await VerifyRepairAsync(Builder(), expression, "INT", "CS01111", reason);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Replacing a function cannot introduce a query into a DEFAULT")]
    public async Task ExecuteAsync_ReplacementReadsTable_ShouldRefuseBeforePublication()
    {
        // Arrange
        var original = Builder();
        await StoreAsync(original, "f()", "INT", "CREATE TABLE src(k INT); CREATE FUNCTION f() RETURNS INT STABLE RETURN 7");
        await using var engine = await Builder().BuildAsync(CancellationToken.None);
        var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session,
            "CREATE OR REPLACE FUNCTION f() RETURNS INT STABLE RETURN (SELECT k FROM src)"));
        await ExecuteAsync(session, "INSERT INTO items(id) VALUES (2)");

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS01076");
        failure.Message.ShouldContain("reads a relation", Case.Sensitive);
        failure.Message.ShouldNotContain("backup");
        (await RowsAsync(session, "SELECT qty FROM items ORDER BY id")).ShouldBe([[7], [7]]);
    }

    private SqlDatabaseEngineBuilder Builder()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("persisted-default");
        builder.Options.RootPath = _root;
        return builder;
    }

    private static async Task<string> StoreAsync(SqlDatabaseEngineBuilder builder, string expression, string type,
        string? setup = null, string? change = null, string references = "")
    {
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        if (setup is not null)
        {
            foreach (string sql in setup.Split(';')) { await ExecuteAsync(session, sql); }
        }
        await ExecuteAsync(session, $"CREATE TABLE items(id INT DEFAULT 90 PRIMARY KEY, qty {type} DEFAULT ({expression}) {references})");
        await ExecuteAsync(session, "INSERT INTO items(id) VALUES (1)");
        database.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
        string stored = table.Columns[1].DefaultLiteral.ShouldNotBeNull();
        if (change is not null)
        {
            foreach (string sql in change.Split(';')) { await ExecuteAsync(session, sql); }
        }
        return stored;
    }

    private async Task VerifyRepairAsync(SqlDatabaseEngineBuilder changed, string stored, string type, string code, params string[] details)
    {
        (string replacement, object expected) = type switch
        {
            "BOOLEAN" => ("FALSE", (object)false),
            "INT[]" => ("ARRAY[9]", 9),
            "TEXT" => ("'new'", "new"),
            "JSON" => ("'[9]'", "[9]"),
            _ => ("9", 9),
        };
        string value = type == "INT[]" ? "qty[1]" : "qty";
        object? original;
        await using (var engine = await changed.BuildAsync(CancellationToken.None))
        {
            var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            original = (await RowsAsync(session, $"SELECT {value} FROM items")).ShouldHaveSingleItem()[0];
            original.ShouldNotBeNull();
            await ExecuteAsync(session, "INSERT INTO items(id, qty) SELECT 2, qty FROM items WHERE id = 1");
            var first = await RefuseAsync(session, "INSERT INTO items(id) VALUES (3)", code, stored);
            foreach (string detail in details) { first.Message.ShouldContain(detail, Case.Sensitive); }
            var second = await RefuseAsync(session, "UPDATE items SET qty = DEFAULT WHERE id = 1", code, stored);
            second.Message.ShouldBe(first.Message);
            second.ShouldNotBeSameAs(first);
            if (type == "INT")
            {
                await RefuseAsync(session, "ALTER TABLE items ALTER COLUMN qty TYPE BIGINT", code, stored);
            }
            (await RowsAsync(session, $"SELECT {value} FROM items ORDER BY id")).ShouldBe([[original], [original]]);
            await ExecuteAsync(session, $"ALTER TABLE items ALTER COLUMN qty SET DEFAULT {replacement}");
        }

        await using var reopened = await Builder().BuildAsync(CancellationToken.None);
        var repaired = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await repaired.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(reader, "INSERT INTO items(id) VALUES (3)");
        (await RowsAsync(reader, $"SELECT {value} FROM items WHERE id = 3")).ShouldBe([[expected]]);
        (await RowsAsync(reader, $"SELECT {value} FROM items WHERE id = 1")).ShouldBe([[original]]);
    }

    private static async Task<DatabaseException> RefuseAsync(SqlDatabaseSession session, string sql, string code, string stored)
    {
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code, sql);
        failure.Message.ShouldContain("dbo.items", Case.Sensitive);
        failure.Message.ShouldContain(stored, Case.Sensitive);
        failure.Message.ShouldContain("ALTER TABLE \"dbo\".\"items\" ALTER COLUMN \"qty\" SET DEFAULT", Case.Sensitive);
        failure.Message.ShouldContain("DROP DEFAULT", Case.Sensitive);
        failure.Message.ShouldNotContain("damaged");
        failure.Message.ShouldNotContain("backup");
        return failure;
    }

    private static Task<DatabaseResult> ExecuteAsync(SqlDatabaseSession session, string sql)
        => session.ExecuteAsync(sql, cancellationToken: CancellationToken.None).AsTask();

    private static async Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (await ExecuteAsync(session, sql)).ShouldBeAssignableTo<DatabaseResultSet>();
        return await SqlT1ScalarTests.ReadAsync(result);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }
}
