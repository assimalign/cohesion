using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    private const string adoptionOutcomes = "SELECT outcome FROM dbo.__cohesion_changes ORDER BY position";
    private const string itemIds = "SELECT Id FROM items ORDER BY Id";

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should adopt an automatic schema, check the result and apply only new changes later")]
    public async Task BuildAsync_AutomaticSchema_ShouldAdoptAndKeepItsRowsAndDocument()
    {
        // Arrange
        var schema = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t => t.Column("Id").IntType())));
        await using (var seed = await Builder().AddDatabase(schema).BuildAsync())
        { await ExecuteAsync(seed, "INSERT INTO items VALUES (10)"); }
        static void Declare(SqlChangeLogBuilder log)
        {
            log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)");
            log.ChangeSet("load").Sql("INSERT INTO items VALUES (20)");
        }

        // Act
        await using (var first = await Builder().AddDatabase("app", db => db.Schema(schema).ChangeLog(Declare)).BuildAsync())
        {
            (await ValuesAsync(first, recordedIds)).ShouldBe(["schema:1", "items", "load", "schema"]);
            (await ValuesAsync(first, adoptionOutcomes)).ShouldBe(["Migrated", "Adopted", "Applied", "Checked"]);
            (await ValuesAsync(first, recordedRuns)).ShouldBe([1L, 2L, 2L, 2L]);
            (await ValuesAsync(first, itemIds)).ShouldBe([10, 20]);
        }
        await using var next = await ApplyAsync(log =>
        {
            Declare(log);
            log.ChangeSet("more").Sql("INSERT INTO items VALUES (30)");
        });

        // Assert
        (await ValuesAsync(next, recordedIds)).ShouldBe(["schema:1", "items", "load", "schema", "more"]);
        (await ValuesAsync(next, recordedRuns)).ShouldBe([1L, 2L, 2L, 2L, 3L]);
        (await ValuesAsync(next, itemIds)).ShouldBe([10, 20, 30]);
        (await ValuesAsync(next, "SELECT digest FROM dbo.__cohesion_schema")).ShouldBe([schema.Compile().Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should adopt a repeatable view and preserve the edit on an older start")]
    public async Task BuildAsync_AdoptedView_ShouldKeepItsFirstPositionAfterReapplication()
    {
        // Arrange
        await using (var seed = await Builder().AddDatabase("app", db => db.Script("legacy", """
            CREATE TABLE T (Id INT NOT NULL, A INT);
            CREATE VIEW V AS SELECT Id FROM T;
            INSERT INTO T VALUES (7, 42)
            """)).BuildAsync(CancellationToken.None)) { }

        // Act
        await using (var first = await ApplyAsync(log => DeclareRelease(log, 1)))
        {
            (await ValuesAsync(first, recordedIds)).ShouldBe(["a", "v"]);
            (await ValuesAsync(first, outcomes)).ShouldBe(["Adopted", "Adopted"]);
        }
        await using (var second = await ApplyAsync(log => DeclareRelease(log, 2))) { }
        List<object?> history;
        await using (var edited = await ApplyAsync(log => DeclareRelease(log, 3)))
        {
            (await ValuesAsync(edited, recordedIds)).ShouldBe(["a", "v", "c", "v", "d"]);
            (await ValuesAsync(edited, outcomes)).ShouldBe(["Adopted", "Adopted", "Applied", "Reapplied", "Applied"]);
            (await ValuesAsync(edited, recordedRuns)).ShouldBe([1L, 1L, 2L, 3L, 3L]);
            history = await ValuesAsync(edited, allRows);
        }
        await using var older = await ApplyAsync(log => DeclareRelease(log, 1));

        // Assert
        (await ValuesAsync(older, allRows)).ShouldBe(history);
        (await ValuesAsync(older, "SELECT Id, A FROM V")).ShouldBe([7, 42]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should adopt through a named data script and run the following data change")]
    public async Task BuildAsync_CompleteDataScript_ShouldAdoptThroughItsNameAndRecordTheOriginalSql()
    {
        // Arrange
        const string create = "CREATE TABLE items (Id INT)";
        const string seed = "INSERT INTO items VALUES (1); -- Ada's script";
        const string rollback = "DELETE FROM items WHERE Id = 1";
        await using (var old = await Builder().AddDatabase("app", db => db.Script("setup", create)
            .Script("seed.v1", seed)).BuildAsync()) { }

        // Act
        await using var engine = await ApplyAsync(log =>
        {
            log.ChangeSet("items").Sql(create);
            log.ChangeSet("seed.v1").Author("O'Brien").Comment("Ada's script").Sql(seed).Rollback(rollback);
            log.ChangeSet("extra").Sql("INSERT INTO items VALUES (2)");
        });

        // Assert
        (await ValuesAsync(engine, itemIds)).ShouldBe([1, 2]);
        (await ValuesAsync(engine, recordedIds)).ShouldBe(["items", "seed.v1", "extra"]);
        (await ValuesAsync(engine, adoptionOutcomes)).ShouldBe(["Adopted", "Adopted", "Applied"]);
        const string adopted = " FROM dbo.__cohesion_changes WHERE outcome = 'Adopted' ORDER BY position";
        (await ValuesAsync(engine, "SELECT position" + adopted)).ShouldBe([1L, 2L]);
        (await ValuesAsync(engine, "SELECT run" + adopted)).ShouldBe([1L, 1L]);
        (await ValuesAsync(engine, "SELECT author" + adopted)).ShouldBe([null, "O'Brien"]);
        (await ValuesAsync(engine, "SELECT comment" + adopted)).ShouldBe([null, "Ada's script"]);
        (await ValuesAsync(engine, "SELECT checksum" + adopted)).ShouldBe([SqlChangeChecksum.Compute(create), SqlChangeChecksum.Compute(seed)]);
        (await ValuesAsync(engine, "SELECT applied_at" + adopted)).ShouldAllBe(value => value is DateTimeOffset);
        (await ValuesAsync(engine, "SELECT schema_digest" + adopted)).ShouldBe([null, null]);
        (await ValuesAsync(engine, "SELECT body" + adopted)).ShouldBe([create, seed]);
        (await ValuesAsync(engine, "SELECT rollback_body" + adopted)).ShouldBe([null, rollback]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should adopt the entire log across schema, script and session objects")]
    public async Task BuildAsync_MixedOrigins_ShouldIgnoreColumnPositionsAndKeepUnrelatedObjects()
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app", db => db
            .Schema(s => s.Table("items", t => t.Column("Id").IntType()))
            .Script("setup", "CREATE TABLE labels (Label TEXT, Id INT)")).BuildAsync())
        {
            await ExecuteAsync(old, "CREATE TABLE codes (Id INT)");
            await ExecuteAsync(old, "CREATE TABLE unrelated (Id INT)");
            await ExecuteAsync(old, "INSERT INTO unrelated VALUES (42)");
        }
        static void Declare(SqlChangeLogBuilder log)
        {
            log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)");
            log.ChangeSet("labels").Sql("CREATE TABLE LABELS (id INT, label TEXT)");
            log.ChangeSet("codes").Sql("CREATE TABLE codes (Id INT)");
        }

        // Act
        await using (var adopted = await ApplyAsync(Declare)) { }
        await using var verified = await ApplyAsync(Declare, SqlProvisioningMode.Verify);

        // Assert
        (await ValuesAsync(verified, adoptionOutcomes)).ShouldBe(["Migrated", "Adopted", "Adopted", "Adopted"]);
        (await ValuesAsync(verified, "SELECT Id FROM unrelated")).ShouldBe([42]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should run the whole log when only unrelated objects exist")]
    public async Task BuildAsync_NoSharedObjects_ShouldMatchBeforeTheFirstChange()
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app").BuildAsync())
        { await ExecuteAsync(old, "CREATE TABLE unrelated (Id INT)"); }

        // Act
        await using var engine = await ApplyAsync(CreateItems);

        // Assert
        (await ValuesAsync(engine, tables)).ShouldBe(["items", "unrelated", "__cohesion_changes"], ignoreOrder: true);
        (await ValuesAsync(engine, adoptionOutcomes)).ShouldBe(["Applied"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should match a table that a later change drops")]
    public async Task BuildAsync_DroppedLater_ShouldAdoptTheTableAndMoveItsData()
    {
        // Arrange
        const string stage = "CREATE TABLE staging (Id INT)";
        await using (var old = await Builder().AddDatabase("app", db => db.Script("setup", stage)).BuildAsync())
        { await ExecuteAsync(old, "INSERT INTO staging VALUES (42)"); }

        // Act
        await using var engine = await ApplyAsync(log =>
        {
            log.ChangeSet("stage").Sql(stage);
            log.ChangeSet("move").Sql("""
                CREATE TABLE items (Id INT);
                INSERT INTO items SELECT Id FROM staging;
                DROP TABLE staging;
                """);
        });

        // Assert
        (await ValuesAsync(engine, itemIds)).ShouldBe([42]);
        (await ValuesAsync(engine, tables)).ShouldNotContain("staging");
        (await ValuesAsync(engine, adoptionOutcomes)).ShouldBe(["Adopted", "Applied"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should report the closest change set without writing anything")]
    public async Task BuildAsync_NoMatchingPoint_ShouldExplainTheDifferenceBeforeAnyScript()
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app").BuildAsync())
        { await ExecuteAsync(old, "CREATE TABLE items (Id BIGINT)"); }
        var builder = Builder().AddDatabase("app", db => db.Script("before", "CREATE TABLE earlier (Id INT)")
            .ChangeLog(log =>
            {
                log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)");
                log.ChangeSet("more").Sql("CREATE TABLE extras (Id INT)");
            }));

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03204");
        failure.Message.ShouldBe("SQL engine 'changelog', database 'app', change log. " +
            "The database matches no point in the change log. Closest after change set 'items'.\n" +
            "table dbo.items, column Id: the change log produces INTEGER, the database has BIGINT.");
        await using var reopened = await Builder().AddDatabase("app", db => db.Scripts((_, receipts, _) =>
        {
            receipts.ShouldBeEmpty();
            return new([]);
        })).BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldBe(["items"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should prefer the same table with a different key name to a missing table")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_AdoptUnnamedKey_ShouldShowBothNamesAtClosestPoint(bool unrelatedTable)
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app").BuildAsync())
        {
            await ExecuteAsync(old, "CREATE TABLE T (Id INT NOT NULL PRIMARY KEY)");
            if (unrelatedTable) { await ExecuteAsync(old, "CREATE TABLE Other (A INT PRIMARY KEY, B INT, C INT)"); }
        }

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await ApplyAsync(log =>
            log.ChangeSet("create").Sql("CREATE TABLE T (Id INT NOT NULL, CONSTRAINT PK_T PRIMARY KEY (Id))")));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03204");
        failure.Message.ShouldBe(logFailure + "The database matches no point in the change log. Closest after change set 'create'.\n" +
            "table dbo.T, constraint PK_T: only the change log produces it.\n" +
            "table dbo.T, constraint PrimaryKey_T_Id_0: only the database has it.");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should adopt a foreign key even when an unrelated table reuses its target key name")]
    public async Task BuildAsync_UnrelatedKeyName_ShouldNotPreventAdoption()
    {
        // Arrange
        const string parent = "CREATE TABLE Parent (Id INT CONSTRAINT PK PRIMARY KEY)";
        const string child = "CREATE TABLE Child (Id INT CONSTRAINT FK REFERENCES Parent (Id))";
        await using (var old = await Builder().AddDatabase("app").BuildAsync())
        {
            await ExecuteAsync(old, parent);
            await ExecuteAsync(old, child);
            await ExecuteAsync(old, "CREATE TABLE Other (Id INT CONSTRAINT PK PRIMARY KEY)");
        }

        // Act
        await using var engine = await ApplyAsync(log => log.ChangeSet("existing").Sql(parent + "; " + child));

        // Assert
        (await ValuesAsync(engine, adoptionOutcomes)).ShouldBe(["Adopted"]);
        (await ValuesAsync(engine, tables)).ShouldContain("Other");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should recognize a database with only one non-table object")]
    [InlineData("CREATE SCHEMA sales")]
    [InlineData("CREATE VIEW answer AS SELECT 42 AS id")]
    [InlineData("CREATE TYPE mood AS ENUM ('happy', 'sad')")]
    [InlineData("CREATE DOMAIN amount AS DECIMAL(10,2)")]
    [InlineData("CREATE FUNCTION answer() RETURNS INT RETURN 42")]
    public async Task BuildAsync_NoTable_ShouldAdoptAnExistingDefinition(string definition)
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app").BuildAsync())
        { await ExecuteAsync(old, definition); }

        // Act
        await using var engine = await ApplyAsync(log => log.ChangeSet("initial").Sql(definition));

        // Assert
        (await ValuesAsync(engine, adoptionOutcomes)).ShouldBe(["Adopted"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should compare details used only for adoption")]
    [InlineData("CREATE VIEW answer AS SELECT 42 AS id", "CREATE VIEW answer AS SELECT 43 AS id")]
    [InlineData("CREATE TYPE mood AS ENUM ('yes','no')", "CREATE TYPE mood AS ENUM ('Yes','no')")]
    [InlineData("CREATE DOMAIN price AS INT", "CREATE DOMAIN price AS BIGINT")]
    [InlineData("CREATE FUNCTION answer() RETURNS INT RETURN 42", "CREATE FUNCTION answer() RETURNS BIGINT RETURN 42")]
    [InlineData("CREATE TABLE t (n INT GENERATED ALWAYS AS IDENTITY)", "CREATE TABLE t (n INT GENERATED BY DEFAULT AS IDENTITY)")]
    [InlineData("CREATE TABLE t (n INT, g INT GENERATED ALWAYS AS (n + 1))", "CREATE TABLE t (n INT, g INT GENERATED ALWAYS AS (n + 2))")]
    [InlineData("CREATE TABLE t (n INT[])", "CREATE TABLE t (n BIGINT[])")]
    public async Task BuildAsync_DifferentDefinition_ShouldRefuseAdoption(string existing, string declared)
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app").BuildAsync())
        { await ExecuteAsync(old, existing); }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() =>
            ApplyAsync(log => log.ChangeSet("initial").Sql(declared)));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03204");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldNotContain("__cohesion_changes");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should stop the second run of the log before writing adoption history")]
    public async Task BuildAsync_CancelDuringAdoption_ShouldStopBeforeTheNextChange()
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app").BuildAsync())
        { await ExecuteAsync(old, "CREATE TABLE items (Id INT)"); }
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        var builder = Builder();
        builder.Functions.Add(SqlScalarFunction.Create("observe_run", (int value) =>
        {
            if (++calls == 3) { cancellation.Cancel(); }
            return value;
        }));
        builder.AddDatabase("app", db => db.ChangeLog(log =>
        {
            log.ChangeSet("items").Sql("CREATE TABLE items (Id INT); INSERT INTO items VALUES (observe_run(1))");
            log.ChangeSet("more").Sql("INSERT INTO items VALUES (observe_run(2))");
        }));

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await builder.BuildAsync(cancellation.Token));

        // Assert
        calls.ShouldBe(3);
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldBe(["items"]);
        (await ValuesAsync(reopened, itemIds)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should respect case-sensitive application script receipts")]
    public async Task BuildAsync_DifferentScriptCase_ShouldRunTheDataChange()
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app", db => db
            .Script("setup", initialItems).Script("Seed", "INSERT INTO items VALUES (1)")).BuildAsync()) { }

        // Act
        await using var engine = await ApplyAsync(log =>
        {
            log.ChangeSet("items").Sql(initialItems);
            log.ChangeSet("seed").Sql("INSERT INTO items VALUES (2)");
        });

        // Assert
        (await ValuesAsync(engine, itemIds)).ShouldBe([1, 2]);
        (await ValuesAsync(engine, adoptionOutcomes)).ShouldBe(["Adopted", "Applied"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should ignore history constraints with the same names as user constraints")]
    public async Task BuildAsync_RepeatedConstraintName_ShouldCompareOnlyTheUserTable()
    {
        // Arrange
        const string table = "CREATE TABLE items (Id INT, CONSTRAINT positive CHECK (Id > 0))";
        await using (var old = await Builder().AddDatabase("app", db => db
            .Script(SqlChangeLogHistory.CreateTableScript, SqlChangeLogHistory.CreateTable)
            .Script("setup", "ALTER TABLE dbo.__cohesion_changes ADD CONSTRAINT positive CHECK (run > 0); " + table))
            .BuildAsync()) { }

        // Act
        await using var engine = await ApplyAsync(log => log.ChangeSet("items").Sql(table));

        // Assert
        (await ValuesAsync(engine, adoptionOutcomes)).ShouldBe(["Adopted"]);
    }
}
