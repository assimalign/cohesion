using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlPersistedBindingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cohesion-bindings", Guid.NewGuid().ToString("N"));

    [Theory(DisplayName = "Cohesion Test [Sql] - A stored CHECK refuses every checked write and permits constraint removal")]
    [InlineData("result", "CS01009")]
    [InlineData("type", "CS01111")]
    public async Task Open_UnboundCheck_ShouldRefuseCheckedWritesUntilDropped(string change, string code)
    {
        // Arrange
        string predicate = $"c = 7 OR {Expression(change, "c", check: true)} > 0";
        await StoreAsync($"CREATE TABLE items(id INT PRIMARY KEY, c INT, spare INT, CONSTRAINT ck_qty CHECK ({predicate}))",
            $"CREATE TABLE disposable(c INT CHECK ({predicate}))");
        string[] details = ["ck_qty", "dbo.items", "DROP CONSTRAINT \"ck_qty\""];

        // Act
        await using (var engine = await EngineAsync(change))
        {
            var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            string text = Items(database).Constraints.Single().CheckExpression.ShouldNotBeNull();
            (await RowsAsync(session, "SELECT id,c FROM items")).ShouldBe([[1, 7]]);
            await ExecuteAsync(session, "BEGIN");
            var transaction = session.CurrentTransaction.ShouldNotBeNull();
            await RefuseAsync(session, code, text, details,
                "INSERT INTO items(id,c) VALUES(2,7)",
                "UPDATE items SET spare=1", "UPDATE items SET c=7 WHERE FALSE",
                "INSERT INTO items(id,c) SELECT 2,7 WHERE FALSE",
                "MERGE INTO items USING src ON items.id=src.k WHEN MATCHED THEN DELETE",
                "MERGE INTO items USING src ON items.id=src.k WHEN MATCHED THEN UPDATE SET c=7",
                "MERGE INTO items USING src ON items.id=src.k WHEN NOT MATCHED THEN INSERT(id,c) VALUES(src.k,7)",
                "INSERT INTO items(id,c) VALUES(1,7) ON CONFLICT(id) DO NOTHING",
                "INSERT INTO items(id,c) VALUES(1,7) ON CONFLICT(id) DO UPDATE SET c=7");
            session.CurrentTransaction.ShouldBeSameAs(transaction);
            transaction.State.ShouldBe(TransactionState.Active);
            (await RowsAsync(session, "SELECT id,c,spare FROM items")).ShouldBe([[1, 7, null]]);
            await ExecuteAsync(session, "COMMIT");
            await RefuseAsync(session, code, text, details,
                "ALTER TABLE items ADD CONSTRAINT ck_id CHECK (id > 0)",
                "ALTER TABLE items ADD COLUMN extra INT",
                "ALTER TABLE items ALTER COLUMN c TYPE BIGINT",
                "ALTER TABLE items RENAME COLUMN c TO qty");
            await ExecuteAsync(session, "ALTER TABLE items DROP COLUMN spare");
            await ExecuteAsync(session, "DROP TABLE disposable");
        }

        // Assert
        await RestoreAsync("UPDATE items SET c=8", "SELECT c FROM items", 8);
        await RepairAsync(change, ["DELETE FROM items", "TRUNCATE TABLE items", "ALTER TABLE items DROP CONSTRAINT ck_qty"],
            "INSERT INTO items(id,c) VALUES(2,-1)", "SELECT c FROM items", -1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An unbound unique partial index cannot serve a scan or admit a duplicate")]
    [InlineData("result", "CS01009")]
    [InlineData("type", "CS01111")]
    public async Task Open_UnboundPartialIndex_ShouldExcludeFromPlansAndRefuseMaintenance(string change, string code)
    {
        // Arrange
        await StoreAsync("CREATE TABLE items(id INT PRIMARY KEY, c INT)",
            $"CREATE UNIQUE INDEX ix_qty ON items(c) WHERE {Expression(change, "c")} > 0");

        // Act
        await using (var engine = await EngineAsync(change))
        {
            var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            string text = database.Catalog.GetIndexes(Items(database).ObjectId).Single(index => index.Name == "ix_qty").Predicate.ShouldNotBeNull();
            var plan = await RowsAsync(session, "EXPLAIN SELECT id FROM items WHERE c=7");
            plan.ShouldNotBeEmpty();
            plan.SelectMany(row => row).OfType<string>().ShouldNotContain(cell => cell.Contains("ix_qty", StringComparison.Ordinal));
            (await RowsAsync(session, "SELECT id FROM items WHERE c=7")).ShouldBe([[1]]);
            await RefuseAsync(session, code, text, ["ix_qty", "dbo.items", "DROP INDEX \"ix_qty\" ON \"dbo\".\"items\""],
                "INSERT INTO items VALUES(2,7)", "INSERT INTO items VALUES(2,-1)", "UPDATE items SET c=8",
                "DELETE FROM items", "DELETE FROM items WHERE FALSE",
                "MERGE INTO items USING src ON items.id=src.k WHEN MATCHED THEN DELETE",
                "INSERT INTO items VALUES(1,7) ON CONFLICT(id) DO UPDATE SET c=8",
                "INSERT INTO items VALUES(2,7) ON CONFLICT DO NOTHING");
            (await RowsAsync(session, "SELECT id,c FROM items")).ShouldBe([[1, 7]]);
        }

        // Assert
        await RestoreAsync("UPDATE items SET c=9", "SELECT c FROM items", 9);
        await using (var engine = await EngineAsync(change))
        {
            var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, "TRUNCATE TABLE items");
            (await RowsAsync(session, "SELECT id FROM items")).ShouldBeEmpty();
            var refused = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "INSERT INTO items VALUES(2,7)"));
            AssertDiagnostic(refused, code);
            await ExecuteAsync(session, "DROP INDEX ix_qty ON items");
        }
        await VerifyAsync(change, "INSERT INTO items VALUES(2,7),(3,7)", "SELECT COUNT(*) FROM items", 2L);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Stored generation preserves old values and refuses recomputation")]
    [InlineData("result", "CS01009")]
    [InlineData("missing", "CS01009")]
    [InlineData("type", "CS01111")]
    public async Task Open_UnboundStoredGeneration_ShouldKeepStoredValuesUntilRepaired(string change, string code)
    {
        // Arrange
        string expression = Expression(change, "c");
        await StoreAsync($"CREATE TABLE items(id INT PRIMARY KEY, c INT, qty INT GENERATED ALWAYS AS ({expression}) STORED)",
            $"CREATE TABLE disposable(c INT, qty INT GENERATED ALWAYS AS ({expression}) STORED)");

        // Act
        await using (var engine = await EngineAsync(change))
        {
            var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            string text = Items(database).Columns[2].Generation.ShouldNotBeNull().Text;
            (await RowsAsync(session, "SELECT * FROM items")).ShouldBe([[1, 7, 7]]);
            await RefuseAsync(session, code, text, ["qty", "dbo.items", "ALTER COLUMN \"qty\" DROP EXPRESSION", "DROP COLUMN \"qty\""],
                "INSERT INTO items(id,c) VALUES(2,8)", "UPDATE items SET c=9", "UPDATE items SET id=2",
                "MERGE INTO items USING src ON items.id=src.k WHEN MATCHED THEN UPDATE SET c=8",
                "INSERT INTO items(id,c) VALUES(1,7) ON CONFLICT(id) DO UPDATE SET c=8");
            (await RowsAsync(session, "SELECT * FROM items")).ShouldBe([[1, 7, 7]]);
            await ExecuteAsync(session, "ALTER TABLE disposable DROP COLUMN qty");
        }

        // Assert
        await RestoreAsync("UPDATE items SET c=8", "SELECT qty FROM items", 8);
        await RepairAsync(change, ["ALTER TABLE items ALTER COLUMN qty DROP EXPRESSION"],
            "UPDATE items SET c=9", "SELECT qty FROM items", 8);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A virtual generation failure only reaches statements computing the column")]
    [InlineData("builtin", "CS01009")]
    [InlineData("cast", "CS01111")]
    public async Task Open_UnboundVirtualGeneration_ShouldFailOnlyOnEvaluation(string change, string code)
    {
        // Arrange
        string expression = change == "builtin" ? "ABS(c)" : "CAST(c+0 AS INT)";
        await StoreAsync($"CREATE TABLE items(id INT, c INT, qty INT GENERATED ALWAYS AS ({expression}) VIRTUAL)");

        // Act
        await using (var engine = await EngineAsync(change))
        {
            var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            string text = Items(database).Columns[2].Generation.ShouldNotBeNull().Text;
            await ExecuteAsync(session, "INSERT INTO items(id,c) VALUES(2,8)");
            await ExecuteAsync(session, "UPDATE items SET c=9 WHERE id=2");
            (await RowsAsync(session, "SELECT id,c FROM items ORDER BY id")).ShouldBe([[1, 7], [2, 9]]);
            await RefuseAsync(session, code, text, ["qty", "dbo.items", "DROP COLUMN \"qty\""],
                "SELECT qty FROM items", "SELECT id FROM items WHERE qty>0", "SELECT id FROM items ORDER BY qty",
                "INSERT INTO items(id,c) VALUES(3,8) RETURNING qty");
            (await RowsAsync(session, "SELECT CASE WHEN c>0 THEN c ELSE qty END FROM items ORDER BY id")).ShouldBe([[7], [9]]);
        }

        // Assert
        await RestoreAsync("DELETE FROM items WHERE id=2", "SELECT qty FROM items", 7);
        await RepairAsync(change, ["ALTER TABLE items DROP COLUMN qty"],
            "UPDATE items SET c=10", "SELECT c FROM items WHERE id=1", 10);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A domain CHECK rejects assignment, casts and arguments while unrelated updates run")]
    [InlineData("result", "CS01009")]
    [InlineData("type", "CS01111")]
    public async Task Open_UnboundDomainCheck_ShouldRefuseOnlyDomainCoercions(string change, string code)
    {
        // Arrange
        await StoreAsync($"CREATE DOMAIN positive AS INT CONSTRAINT ck_positive CHECK ({Expression(change, "VALUE", check: true)} > 0)",
            "CREATE FUNCTION accept_qty(x positive) RETURNS INT IMMUTABLE RETURN x",
            "CREATE TABLE items(id INT PRIMARY KEY, c positive)");

        // Act
        await using (var engine = await EngineAsync(change))
        {
            var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            string text = database.Catalog.Domains.Single().CheckExpression.ShouldNotBeNull();
            await ExecuteAsync(session, "UPDATE items SET id=2");
            (await RowsAsync(session, "SELECT id,c FROM items")).ShouldBe([[2, 7]]);
            await RefuseAsync(session, code, text, ["positive", "ck_positive", "DROP DOMAIN \"positive\"", "CREATE DOMAIN \"positive\""],
                "INSERT INTO items VALUES(3,9)", "UPDATE items SET c=8", "UPDATE items SET c=NULL",
                "SELECT CAST(1 AS positive)", "SELECT accept_qty(c) FROM items", "SELECT accept_qty(NULL)");
        }

        // Assert
        await RestoreAsync("UPDATE items SET c=8", "SELECT accept_qty(c) FROM items", 8);
        await RepairAsync(change, ["DELETE FROM items", "DROP FUNCTION accept_qty(positive)", "ALTER TABLE items ALTER COLUMN c TYPE INT",
            "DROP DOMAIN positive", "CREATE DOMAIN positive AS INT CHECK (VALUE > 0)", "ALTER TABLE items ALTER COLUMN c TYPE positive"],
            "INSERT INTO items VALUES(3,9)", "SELECT CAST(c AS positive) FROM items", 9);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A failed SQL body propagates to stored callers and permits function replacement")]
    [InlineData("result", "CS01009")]
    [InlineData("type", "CS01111")]
    public async Task Open_UnboundFunction_ShouldRefuseCallsAndRecoverByReplacement(string change, string code)
    {
        // Arrange
        string expression = Expression(change, "x");
        await StoreAsync($"CREATE FUNCTION calc(x INT) RETURNS INT IMMUTABLE RETURN {expression}",
            $"CREATE FUNCTION spare(x INT) RETURNS INT IMMUTABLE RETURN {expression}",
            "CREATE FUNCTION outer_qty(x INT) RETURNS INT IMMUTABLE RETURN CASE WHEN x=7 THEN x ELSE calc(x) END",
            "CREATE TABLE items(id INT PRIMARY KEY, c INT, CONSTRAINT ck_calc CHECK (c=7 OR calc(c)>0))");

        // Act
        await using (var engine = await EngineAsync(change))
        {
            var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            string text = database.Catalog.Functions.Single(function => function.Name == "calc").Body;
            (await RowsAsync(session, "SELECT id,c FROM items")).ShouldBe([[1, 7]]);
            await RefuseAsync(session, code, text, ["calc", "CREATE OR REPLACE FUNCTION", "DROP FUNCTION"],
                "SELECT calc(7)", "SELECT calc(c) FROM items");
            await RefuseAsync(session, "CS01009", Items(database).Constraints.Single().CheckExpression.ShouldNotBeNull(),
                ["ck_calc", "dbo.items", "calc", "DROP CONSTRAINT"], "UPDATE items SET c=7");
            await RefuseAsync(session, "CS01009", database.Catalog.Functions.Single(function => function.Name == "outer_qty").Body,
                ["outer_qty", "calc", "CREATE OR REPLACE FUNCTION"], "SELECT outer_qty(7)");
            await ExecuteAsync(session, "DROP FUNCTION spare(INT)");
        }

        // Assert
        await RestoreAsync("UPDATE items SET c=8", "SELECT calc(c) FROM items", 8);
        await RepairAsync(change, ["CREATE OR REPLACE FUNCTION calc(x INT) RETURNS INT IMMUTABLE RETURN x+1"],
            "UPDATE items SET c=9", "SELECT outer_qty(c) FROM items", 10);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A stored query body with incompatible alternatives fails only on invocation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_UnboundFunctionQuery_ShouldRefuseTheCall(bool returnsTable)
    {
        // Arrange
        string declaration = returnsTable
            ? "RETURNS TABLE(n INT) LANGUAGE SQL STABLE BEGIN ATOMIC SELECT COALESCE(score(c),1) FROM items; END"
            : "RETURNS INT STABLE RETURN (SELECT COALESCE(score(c),1) FROM items)";
        await StoreAsync("CREATE TABLE items(id INT,c INT)", $"CREATE FUNCTION read_qty() {declaration}");

        // Act
        await using var engine = await Builder("result").BuildAsync(CancellationToken.None);
        var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Assert
        (await RowsAsync(session, "SELECT c FROM items")).ShouldBe([[7]]);
        await RefuseAsync(session, "CS01009", database.Catalog.Functions.Single().Body,
            ["read_qty", "score(INTEGER)", "registers returning TEXT", "CREATE OR REPLACE FUNCTION", "DROP FUNCTION"],
            returnsTable ? "SELECT * FROM read_qty()" : "SELECT read_qty()");
        await ExecuteAsync(session, "DROP FUNCTION read_qty()");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Declared databases validate stored definitions with the statement diagnostic")]
    [InlineData("CREATE TABLE items(id INT,c INT CHECK (COALESCE(score(c),1)>0))", "result", "CS01009")]
    [InlineData("CREATE TABLE items(id INT,c INT CHECK (COALESCE(JSON_VALUE('7', '$' RETURNING amount), c)>0))", "type", "CS01111")]
    [InlineData("CREATE TABLE items(id INT,c INT);CREATE INDEX ix ON items(c) WHERE CAST(c AS amount)>0", "type", "CS01111")]
    [InlineData("CREATE TABLE items(id INT,c INT,g INT GENERATED ALWAYS AS (COALESCE(score(c),1)) STORED)", "result", "CS01009")]
    [InlineData("CREATE TABLE items(id INT,c INT,g INT GENERATED ALWAYS AS (CAST(c+0 AS INT)) VIRTUAL)", "cast", "CS01111")]
    [InlineData("CREATE DOMAIN positive AS INT CHECK (COALESCE(JSON_VALUE('7', '$' RETURNING amount), VALUE)>0);CREATE TABLE items(id INT,c positive)", "type", "CS01111")]
    [InlineData("CREATE FUNCTION calc(x INT) RETURNS INT IMMUTABLE RETURN COALESCE(score(x),1);CREATE TABLE items(id INT,c INT)", "result", "CS01009")]
    [InlineData("CREATE TABLE items(id INT,c INT,qty INT DEFAULT CAST(1 AS amount))", "type", "CS01111")]
    public async Task BuildAsync_UnboundDefinition_ShouldRejectDeclaredDatabase(string ddl, string change, string code)
    {
        // Arrange
        await StoreAsync(ddl.Split(';'));
        var builder = Builder(change);
        builder.AddDatabase("db");

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync(CancellationToken.None));

        // Assert
        AssertDiagnostic(failure, code);
        failure.Message.ShouldContain("database 'db'");
    }

    private static string Expression(string change, string input, bool check = false)
        => change != "type" ? $"COALESCE(score({input}), 1)"
            : check ? $"COALESCE(JSON_VALUE('7', '$' RETURNING amount), {input})" : $"CAST({input} AS amount)";

    private async Task<SqlDatabaseEngine> EngineAsync(string change)
    {
        if (change != "builtin") { return await Builder(change).BuildAsync(CancellationToken.None); }

        // VIRTUAL declarations accept only built-ins. Omit one recorded built-in
        // from the reopening catalog and retain the file and original DDL.
        var catalog = new SqlFunctionCatalog(SqlFunctionCatalog.Standard.Where(function =>
            !function.Name.Equals("ABS", StringComparison.OrdinalIgnoreCase)));
        var engine = SqlDatabaseEngine.CreateUncomposed("stored-bindings", new() { RootPath = _root }, catalog);
        engine.Compose([], []);
        engine.CompleteProvisioningBuild();
        return engine;
    }

    private SqlDatabaseEngineBuilder Builder(string change = "original")
    {
        var builder = SqlDatabaseEngine.CreateBuilder("stored-bindings");
        builder.Options.RootPath = _root;
        if (change != "missing")
        {
            builder.Functions.Add(change == "result"
                ? SqlScalarFunction.Create("score", static (int _) => "text", SqlFunctionVolatility.Immutable)
                : SqlScalarFunction.Create("score", static (int n) => n, SqlFunctionVolatility.Immutable));
        }
        if (change != "type") { builder.Types.Add(SqlType.CreateDomain("amount", SqlType.Integer)); }
        if (change == "cast")
        {
            builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer, static _ => 1, SqlCastContext.Explicit));
        }
        return builder;
    }

    private async Task StoreAsync(params string[] statements)
    {
        await using var engine = await Builder().BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string sql in statements) { await ExecuteAsync(session, sql); }
        await ExecuteAsync(session, "INSERT INTO items(id,c) VALUES(1,7)");
        await ExecuteAsync(session, "CREATE TABLE src(k INT)");
        await ExecuteAsync(session, "INSERT INTO src VALUES(1),(2)");
    }

    private async Task RestoreAsync(string write, string query, object expected)
        => await VerifyAsync("original", write, query, expected);

    private async Task RepairAsync(string change, string[] repair, string write, string query, object expected)
    {
        await using (var engine = await EngineAsync(change))
        {
            var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            foreach (string sql in repair) { await ExecuteAsync(session, sql); }
        }
        await VerifyAsync(change, write, query, expected);
    }

    private async Task VerifyAsync(string change, string write, string query, object expected)
    {
        await using var engine = await EngineAsync(change);
        var database = await engine.OpenDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, write);
        (await RowsAsync(session, query)).ShouldBe([[expected]]);
    }

    private static SqlCatalogTable Items(SqlDatabase database)
    {
        database.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
        return table;
    }

    private static async Task RefuseAsync(SqlDatabaseSession session, string code, string text, string[] details, params string[] statements)
    {
        DatabaseException? previous = null;
        foreach (string sql in statements)
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            {
                if (sql.StartsWith("SELECT", StringComparison.Ordinal) || sql.Contains("RETURNING", StringComparison.Ordinal))
                { await RowsAsync(session, sql); }
                else { await ExecuteAsync(session, sql); }
            }, sql);
            AssertDiagnostic(failure, code);
            failure.Message.ShouldContain(text, Case.Sensitive);
            foreach (string detail in details) { failure.Message.ShouldContain(detail, Case.Sensitive); }
            if (previous is not null)
            {
                failure.ShouldNotBeSameAs(previous);
                failure.Message.ShouldBe(previous.Message, sql);
            }
            previous = failure;
        }
    }

    private static void AssertDiagnostic(DatabaseException failure, string code)
    {
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code, failure.Message);
        diagnostic.Message.ShouldNotBeNull().ShouldContain(code == "CS01009" ? "SQLSTATE 42883" : "SQLSTATE 42P17", Case.Sensitive);
        if (code == "CS01009") { failure.Message.ShouldContain("Register the function as it was", Case.Sensitive); }
        failure.ToString().ShouldNotContain("backup");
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
