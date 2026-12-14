using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed partial class SqlStoredGenerationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - ADD STORED replays every rewrite crash image with either complete definition")]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    [InlineData(StorageCommitDurability.None)]
    public async Task Open_InterruptedGenerationBackfill_ShouldConverge(StorageCommitDurability durability)
    {
        // Arrange a dropped ordinal, a frozen missing value and more than one copy batch.
        var strategy = new CrashCaptureSqlStorageStrategy(durability);
        CrashCaptureSqlStorageStrategy.CrashPointRecorder recorder;
        ulong old;
        await using (var engine = SqlDatabaseEngine.Create("generate", new()
        {
            StorageStrategy = strategy, Durability = durability,
        }))
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await ExecuteAsync(session, "CREATE TABLE t (unused INT, id INT PRIMARY KEY)");
            await ExecuteAsync(session, "INSERT INTO t(id) VALUES " + string.Join(',', Enumerable.Range(1, 65).Select(id => $"({id})")));
            await ExecuteAsync(session, "ALTER TABLE t DROP COLUMN unused");
            await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN n INT DEFAULT 7");
            await ExecuteAsync(session, "ALTER TABLE t ALTER COLUMN n SET DEFAULT 9");
            old = database.Catalog.Tables.Single().ObjectId;

            // Checkpoint after each copy bracket commits, before publication can
            // start reclaiming the previous owner on a background worker.
            int checkpoints = 0;
            SqlPlanExecutor.RewriteStage = (stage, _) =>
            {
                if (stage != "Copied") { return; }
                database.Coordinator.Checkpoint(CancellationToken.None);
                database.CatalogStorage.Checkpoint();
                checkpoints++;
            };
            try
            {
                // Act
                using (recorder = strategy.RecordCrashPoints())
                {
                    await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN g INT GENERATED ALWAYS AS (id+n) STORED NOT NULL UNIQUE");
                }
            }
            finally { SqlPlanExecutor.RewriteStage = null; }
            checkpoints.ShouldBe(2);
        }

        // Assert both the physical identity and the values of every row after each reopen.
        int published = 0;
        for (int point = 0; point < recorder.Count; point++)
        {
            await using var recovered = SqlDatabaseEngine.Create("recover", new()
            {
                StorageStrategy = recorder.Open(point), Durability = durability,
            });
            var database = await recovered.OpenDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            var table = database.Catalog.Tables.Single();
            bool generated = table.ObjectId != old;
            if (generated) { published++; }
            table.Columns.Count.ShouldBe(generated ? 3 : 2);
            (table.FindColumn("g")?.GenerationExpression is not null).ShouldBe(generated);
            database.Catalog.GetIndexes(table.ObjectId).Count.ShouldBe(generated ? 2 : 1);
            var rows = await RowsAsync(session, "SELECT * FROM t ORDER BY id");
            rows.Count.ShouldBe(65);
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].ShouldBe(generated ? new object?[] { i + 1, 7, i + 8 } : new object?[] { i + 1, 7 });
            }
        }
        published.ShouldBeGreaterThan(0);
        published.ShouldBeLessThan(recorder.Count);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A failed generated backfill never publishes values, indexes or the column")]
    public async Task Alter_FailingBackfill_ShouldPreservePriorTable()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t(n INT PRIMARY KEY)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1),(0)");
        var old = database.Catalog.Tables.Single().ObjectId;

        await RefuseAsync(session, "ALTER TABLE t ADD g INT GENERATED ALWAYS AS (1/n) STORED UNIQUE", "CS02001");
        await RefuseAsync(session, "ALTER TABLE t ADD g INT GENERATED ALWAYS AS (1) STORED UNIQUE", "CS03037");

        database.Catalog.Tables.Single().ObjectId.ShouldBe(old);
        (await RowsAsync(session, "SELECT * FROM t ORDER BY n")).Select(row => row.Single()).ShouldBe(new object?[] { 0, 1 });
        await ExecuteAsync(session, "ALTER TABLE t ADD g INT GENERATED ALWAYS AS (n+1) STORED CHECK(g>0)");
        (await RowsAsync(session, "SELECT g FROM t ORDER BY n")).Select(row => row.Single()).ShouldBe(new object?[] { 1, 2 });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Renames rebind generated references on reopen and DROP EXPRESSION preserves the stored bytes")]
    public async Task Alter_RenameAndDropExpression_ShouldPreserveData()
    {
        string root = Path.Combine(Path.GetTempPath(), "sql-stored-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var engine = SqlDatabaseEngine.Create("write", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("db");
                await using var session = await database.CreateSessionAsync();
                await ExecuteAsync(session, "CREATE FUNCTION add_ten(x INT) RETURNS INT IMMUTABLE RETURN x+10");
                await ExecuteAsync(session, "CREATE TABLE t (n INT, g INT GENERATED ALWAYS AS (add_ten(t.n)) STORED)");
                await ExecuteAsync(session, "INSERT INTO t VALUES(2)");
                await ExecuteAsync(session, "ALTER TABLE t RENAME COLUMN n TO base_value");
                await ExecuteAsync(session, "ALTER TABLE t RENAME COLUMN g TO total");
                await ExecuteAsync(session, "ALTER TABLE t RENAME TO sales");
                await ExecuteAsync(session, "ALTER TABLE sales ALTER COLUMN total SET NOT NULL");
                await ExecuteAsync(session, "CREATE INDEX ix ON sales(total)");
            }

            await using (var engine = SqlDatabaseEngine.Create("read", new() { RootPath = root }))
            {
                var database = await engine.OpenDatabaseAsync("db");
                await using var session = await database.CreateSessionAsync();
                var expression = database.Catalog.Tables.Single().Columns[1].GenerationExpression.ShouldNotBeNull();
                expression.ShouldContain("base_value");
                expression.ShouldContain("sales");
                await RefuseAsync(session, "DROP FUNCTION add_ten(INT)", "CS03302");
                var fields = await RowsAsync(session, "SELECT is_generated,generation_expression,column_default FROM information_schema.columns " +
                    "WHERE table_name='sales' ORDER BY ordinal_position");
                fields[0].ShouldBe(new object?[] { "NEVER", null, null });
                fields[1].ShouldBe(new object?[] { "ALWAYS", expression, null });
                (await RowsAsync(session, "SELECT total FROM sales")).Single()[0].ShouldBe(12);
                await ExecuteAsync(session, "UPDATE sales SET base_value=9");
                (await RowsAsync(session, "SELECT base_value FROM sales WHERE total=19")).Single()[0].ShouldBe(9);
                (await RowsAsync(session, "SELECT base_value FROM sales WHERE total=12")).ShouldBeEmpty();
                await ExecuteAsync(session, "ALTER TABLE sales ALTER COLUMN total DROP EXPRESSION");
                var generation = database.Catalog.DdlGeneration;
                await ExecuteAsync(session, "ALTER TABLE sales ALTER COLUMN total DROP EXPRESSION IF EXISTS");
                database.Catalog.DdlGeneration.ShouldBe(generation);
                await RefuseAsync(session, "ALTER TABLE sales ALTER COLUMN total DROP EXPRESSION", "CS03089");
            }

            await using var final = SqlDatabaseEngine.Create("ordinary", new() { RootPath = root });
            var reopened = await final.OpenDatabaseAsync("db");
            await using var writer = await reopened.CreateSessionAsync();
            reopened.Catalog.Tables.Single().Columns[1].GenerationExpression.ShouldBeNull();
            await ExecuteAsync(writer, "UPDATE sales SET base_value=5");
            (await RowsAsync(writer, "SELECT total FROM sales")).Single()[0].ShouldBe(19);
            await ExecuteAsync(writer, "UPDATE sales SET total=1");
            (await RowsAsync(writer, "SELECT total FROM sales")).Single()[0].ShouldBe(1);
            await ExecuteAsync(writer, "ALTER TABLE sales DROP COLUMN base_value");
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Domain and collation checks see generated values through fast ADD and rewrite")]
    public async Task Alter_DomainGeneration_ShouldValidateOnlyAssignedValues()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE DOMAIN positive AS INT CHECK (VALUE IS NOT NULL AND VALUE>0)");
        await ExecuteAsync(session, "CREATE TABLE t(n INT, label TEXT, g positive GENERATED ALWAYS AS (n+1) STORED, " +
            "ok BOOLEAN GENERATED ALWAYS AS (label COLLATE case_insensitive = 'x') STORED)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,'X')");

        await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN memo TEXT");
        await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN h INT GENERATED ALWAYS AS (n+2) STORED");
        await RefuseAsync(session, "UPDATE t SET n=-1", "CS03038");
        await ExecuteAsync(session, "UPDATE t SET n=4,label='y'");

        (await RowsAsync(session, "SELECT g,ok,h FROM t")).Single().ShouldBe(new object?[] { 5, false, 6 });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - ADD with generated references validates existing values before publication")]
    public async Task Alter_ReferenceBackfill_ShouldCheckGeneratedKey()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE p(id INT PRIMARY KEY)");
        await ExecuteAsync(session, "CREATE TABLE t(n INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1)");
        const string add = "ALTER TABLE t ADD g INT GENERATED ALWAYS AS (n+1) STORED REFERENCES p(id)";

        await RefuseAsync(session, add, "CS03039");
        await ExecuteAsync(session, "INSERT INTO p VALUES(2)");
        await ExecuteAsync(session, add);

        (await RowsAsync(session, "SELECT g FROM t")).Single()[0].ShouldBe(2);
        await RefuseAsync(session, "UPDATE t SET n=2", "CS03039");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Function and type dependencies protect generation until DROP EXPRESSION")]
    public async Task Alter_Dependencies_ShouldRequireImmutableSignature()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE FUNCTION f(n INT) RETURNS INT IMMUTABLE RETURN n+1");
        await ExecuteAsync(session, "CREATE DOMAIN positive AS INT CHECK (VALUE>0)");
        await ExecuteAsync(session, "CREATE TABLE t (a INT, b INT, g INT GENERATED ALWAYS AS (f(CAST(a AS positive))) STORED)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (2,1)");

        await RefuseAsync(session, "DROP FUNCTION f(INT)", "CS03302");
        await RefuseAsync(session, "DROP DOMAIN positive", "CS03302");
        await RefuseAsync(session, "CREATE OR REPLACE FUNCTION f(n INT) RETURNS INT VOLATILE RETURN n+2", "CS03087");
        await RefuseAsync(session, "CREATE OR REPLACE FUNCTION f(n INT) RETURNS BIGINT IMMUTABLE RETURN n+2", "CS03304");
        await RefuseAsync(session, "ALTER TABLE t DROP COLUMN a", "CS03056");
        await RefuseAsync(session, "ALTER TABLE t ALTER a TYPE BIGINT", "CS03056");
        await RefuseAsync(session, "ALTER TABLE t ALTER g TYPE BIGINT", "CS03087");
        await RefuseAsync(session, "ALTER TABLE t ALTER g SET DEFAULT 4", "CS03087");
        await RefuseAsync(session, "ALTER TABLE t ALTER g DROP DEFAULT", "CS03087");
        await RefuseAsync(session, "ALTER TABLE t ALTER g ADD GENERATED ALWAYS AS IDENTITY", "CS03087");
        await ExecuteAsync(session, "ALTER TABLE t ALTER b TYPE BIGINT");
        await ExecuteAsync(session, "CREATE OR REPLACE FUNCTION f(n INT) RETURNS INT IMMUTABLE RETURN n+2");

        (await RowsAsync(session, "SELECT g FROM t")).Single()[0].ShouldBe(3);
        await ExecuteAsync(session, "UPDATE t SET b=4");
        (await RowsAsync(session, "SELECT g FROM t")).Single()[0].ShouldBe(4);
        await ExecuteAsync(session, "ALTER TABLE t ALTER g DROP EXPRESSION");
        await ExecuteAsync(session, "DROP FUNCTION f(INT)");
        await ExecuteAsync(session, "DROP DOMAIN positive");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A generated foreign key checks the computed value and permits delete cascade")]
    public async Task Execute_ReferencingGeneratedKey_ShouldEnforceAndCascade()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE p (id INT PRIMARY KEY)");
        await ExecuteAsync(session, "CREATE TABLE t(a INT, g INT GENERATED ALWAYS AS (a+1) STORED REFERENCES p(id) ON DELETE CASCADE)");
        await ExecuteAsync(session, "INSERT INTO p VALUES(3)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(2)");

        await RefuseAsync(session, "UPDATE t SET a=9", "CS03039");
        await RefuseAsync(session, "INSERT INTO t VALUES(0)", "CS03039");
        await ExecuteAsync(session, "DELETE FROM p");

        (await RowsAsync(session, "SELECT * FROM t")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Assignment modifiers, CASE and generated positional slots survive the write")]
    public async Task Insert_PositionalGeneration_ShouldPreserveSlotsAndCoerce()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t(n INT, g DECIMAL(5,1) GENERATED ALWAYS AS (CASE WHEN n > 0 THEN n ELSE 2.54 END) STORED, b INT DEFAULT 9)");
        await RefuseAsync(session, "INSERT INTO t VALUES(1,2)", "CS03088");

        await ExecuteAsync(session, "INSERT INTO t VALUES(1,DEFAULT,5)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(0)");

        var rows = await RowsAsync(session, "SELECT g,b FROM t ORDER BY n");
        rows[0].ShouldBe(new object?[] { 2.5m, 9 });
        rows[1].ShouldBe(new object?[] { 1m, 5 });
    }
}
