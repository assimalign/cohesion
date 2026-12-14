using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed partial class SqlVirtualGenerationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Virtual reads and writes agree with the stored twin before and after each change")]
    public async Task Execute_GenerationCorpus_ShouldMatchStoredTwin()
    {
        await using var engine = CreateEngine();
        await using var stored = await (await engine.CreateDatabaseAsync("stored")).CreateSessionAsync();
        await using var computed = await (await engine.CreateDatabaseAsync("computed")).CreateSessionAsync();
        var reads = File.ReadAllLines(Corpus("Reads"));

        foreach (var line in File.ReadLines(Corpus("Writes")))
        {
            if (line == "-- reads")
            {
                foreach (var query in reads) { await CompareAsync(query); }
            }
            else { await CompareAsync(line); }
        }

        async Task CompareAsync(string statement)
        {
            string[] parts = statement.Split(" -- ");
            string left = parts[0].Replace("{kind}", "STORED", StringComparison.Ordinal);
            string right = parts[0].Replace("{kind}", "VIRTUAL", StringComparison.Ordinal);
            if (parts.Length == 2)
            {
                await RefuseAsync(stored, left, parts[1]);
                await RefuseAsync(computed, right, parts[1]);
                return;
            }

            var expected = await ExecuteAsync(stored, left);
            var actual = await ExecuteAsync(computed, right);
            actual.Status.ShouldBe(expected.Status, statement);
            actual.AffectedCount.ShouldBe(expected.AffectedCount, statement);
            actual.Diagnostics.Select(item => item.Code).ShouldBe(expected.Diagnostics.Select(item => item.Code), statement);
            if (expected is not DatabaseResultSet set)
            {
                (actual is DatabaseResultSet).ShouldBeFalse(statement);
                return;
            }

            await using var first = set;
            await using var second = actual.ShouldBeAssignableTo<DatabaseResultSet>(statement);
            first.Columns.Select(column => (column.Name, column.Type, column.MaxLength, column.IsNullable))
                .ShouldBe(second.Columns.Select(column => (column.Name, column.Type, column.MaxLength, column.IsNullable)), statement);
            await using var cursor = second.GetRowsAsync(CancellationToken.None).GetAsyncEnumerator();
            await foreach (var row in first.GetRowsAsync(CancellationToken.None))
            {
                (await cursor.MoveNextAsync()).ShouldBeTrue(statement);
                Enumerable.Range(0, row.FieldCount).Select(cursor.Current.GetValue)
                    .ShouldBe(Enumerable.Range(0, row.FieldCount).Select(row.GetValue), statement);
            }
            (await cursor.MoveNextAsync()).ShouldBeFalse(statement);
        }

        static string Corpus(string name, [CallerFilePath] string file = "")
            => Path.Combine(Path.GetDirectoryName(file)!, "TestObjects", "VirtualGeneration" + name + ".sql");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Virtual generation evaluates only when read, including the bare spelling")]
    [InlineData("")]
    [InlineData(" VIRTUAL")]
    public async Task Execute_LazyGeneration_ShouldDeferErrorsToReference(string spelling)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, $"CREATE TABLE t (n INT, g INT GENERATED ALWAYS AS (12/n){spelling}, k INT DEFAULT 8)");
        await ExecuteAsync(session, "CREATE TABLE twin (n INT, g INT GENERATED ALWAYS AS (12/n) STORED, k INT DEFAULT 8)");
        await RefuseAsync(session, "INSERT INTO twin VALUES(0)", "CS02001");
        await ExecuteAsync(session, "CREATE INDEX ix_twin ON twin(g)");
        await RefuseAsync(session, "CREATE INDEX ix_t ON t(g)", "CS03090");

        await ExecuteAsync(session, "INSERT INTO t VALUES (0),(3)");
        await ExecuteAsync(session, "UPDATE t SET k=9 WHERE n=0");
        (await RowsAsync(session, "SELECT g FROM t WHERE n<>0")).Single()[0].ShouldBe(4);
        (await RowsAsync(session, "SELECT CASE WHEN n=0 THEN k ELSE g END FROM t ORDER BY n"))
            .Select(row => row[0]).ShouldBe(new object?[] { 9, 4 });
        await RefuseAsync(session, "SELECT g FROM t WHERE n=0", "CS02001");
        await RefuseAsync(session, "INSERT INTO t VALUES(0) RETURNING *", "CS02001");
        (await RowsAsync(session, "SELECT n FROM t ORDER BY n")).Count.ShouldBe(2);
        await ExecuteAsync(session, "UPDATE t SET n=6 WHERE n=0");
        (await RowsAsync(session, "SELECT * FROM t WHERE n=6")).Single().ShouldBe(new object?[] { 6, 2, 9 });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Virtual expressions, keys, dependencies and unsupported ALTERs are refused at definition")]
    [InlineData("CREATE TABLE bad (n INT, g INT GENERATED ALWAYS AS (g))", "CS03087")]
    [InlineData("CREATE TABLE bad (g INT GENERATED ALWAYS AS (h), h INT GENERATED ALWAYS AS (1) STORED)", "CS03087")]
    [InlineData("CREATE TABLE bad (g INT GENERATED ALWAYS AS (h) STORED, h INT GENERATED ALWAYS AS (1))", "CS03087")]
    [InlineData("CREATE TABLE bad (g INT GENERATED ALWAYS AS (h), h INT GENERATED ALWAYS AS (1))", "CS03087")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (g) STORED", "CS03087")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (g)", "CS03087")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (CASE WHEN TRUE THEN n ELSE f(n) END)", "CS03090")]
    [InlineData("CREATE TABLE bad (n positive, g INT GENERATED ALWAYS AS (n+1))", "CS03090")]
    [InlineData("ALTER TABLE t ADD h positive GENERATED ALWAYS AS (n)", "CS03090")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (CAST(n AS positive))", "CS03090")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (@p)", "CS03087")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (SUM(n))", "CS03087")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (CURRENT_TIMESTAMP)", "CS03087")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS ((SELECT 1))", "CS03087")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (ROW_NUMBER() OVER ())", "CS05076")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (NEXT VALUE FOR seq)", "CS03074")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (readings(n))", "CS01094")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (n>0)", "CS02064")]
    [InlineData("CREATE INDEX ix ON t(g)", "CS03090")]
    [InlineData("CREATE UNIQUE INDEX ix ON t(n,g DESC)", "CS03090")]
    [InlineData("CREATE INDEX ix ON t(n) INCLUDE (g)", "CS03090")]
    [InlineData("CREATE INDEX ix ON t(n) WHERE g+1>10", "CS03090")]
    [InlineData("CREATE TABLE bad(n INT,g INT GENERATED ALWAYS AS (n) PRIMARY KEY)", "CS03090")]
    [InlineData("CREATE TABLE bad(n INT,g INT GENERATED ALWAYS AS (n) VIRTUAL UNIQUE)", "CS03090")]
    [InlineData("CREATE TABLE bad(n INT,g INT GENERATED ALWAYS AS (n), UNIQUE(n,g))", "CS03090")]
    [InlineData("ALTER TABLE t ADD PRIMARY KEY(g)", "CS03090")]
    [InlineData("ALTER TABLE t ADD UNIQUE(g)", "CS03090")]
    [InlineData("ALTER TABLE t ADD h INT GENERATED ALWAYS AS (n) UNIQUE", "CS03090")]
    [InlineData("ALTER TABLE t ADD FOREIGN KEY(g) REFERENCES p(id)", "CS03090")]
    [InlineData("CREATE TABLE bad(n INT REFERENCES t(g))", "CS03090")]
    [InlineData("ALTER TABLE t ALTER g ADD GENERATED ALWAYS AS IDENTITY", "CS03087")]
    [InlineData("ALTER TABLE t ALTER g SET DEFAULT 1", "CS03087")]
    [InlineData("ALTER TABLE t ALTER g DROP EXPRESSION", "CS03090")]
    [InlineData("ALTER TABLE t ALTER g DROP EXPRESSION IF EXISTS", "CS03090")]
    [InlineData("ALTER TABLE t ALTER g SET EXPRESSION AS (n)", "CK00001")]
    [InlineData("ALTER TABLE t ALTER g TYPE BIGINT", "CS03087")]
    [InlineData("ALTER TABLE t ALTER n TYPE BIGINT", "CS03056")]
    [InlineData("ALTER TABLE t DROP COLUMN n", "CS03056")]
    public async Task Declare_UnsupportedGeneration_ShouldRefuseBeforePublication(string sql, string code)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE DOMAIN positive AS INT CHECK (VALUE>0)");
        await ExecuteAsync(session, "CREATE FUNCTION f(x INT) RETURNS INT IMMUTABLE RETURN x+1");
        await ExecuteAsync(session, "CREATE FUNCTION readings(p INT) RETURNS SETOF INT LANGUAGE SQL IMMUTABLE BEGIN ATOMIC SELECT p; END");
        await ExecuteAsync(session, "CREATE TABLE p (id INT PRIMARY KEY)");
        await ExecuteAsync(session, "CREATE TABLE t(n INT,g INT GENERATED ALWAYS AS (n+1) VIRTUAL)");
        var generation = database.Catalog.DdlGeneration;

        await RefuseAsync(session, sql, code);

        database.Catalog.DdlGeneration.ShouldBe(generation);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Native calls and application casts are rejected even in unused branches")]
    public async Task Declare_RegisteredExtensions_ShouldRefuseBeforeInvocation()
    {
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("virtual-extensions");
        builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
            _ => { calls++; return 1; }, SqlCastContext.Explicit));
        builder.Functions.Add(SqlScalarFunction.Create("next_int", (int value) =>
        { calls++; return value + 1; }, SqlFunctionVolatility.Immutable));
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();

        await RefuseAsync(session, "CREATE TABLE t(n INT, g INT GENERATED ALWAYS AS (next_int(n)))", "CS03090");
        await RefuseAsync(session, "CREATE TABLE t(n INT, g INT GENERATED ALWAYS AS (CASE WHEN TRUE THEN n ELSE CAST(FALSE AS INT) END))", "CS03090");

        calls.ShouldBe(0);
    }

    private static async Task RefuseAsync(SqlDatabaseSession session, string sql, string code)
    {
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));
        failure.Diagnostics.First().Code.ShouldBe(code, sql + " " + failure.Message);
    }
}
