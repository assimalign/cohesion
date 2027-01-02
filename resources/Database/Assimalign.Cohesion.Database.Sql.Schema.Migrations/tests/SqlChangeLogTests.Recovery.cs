using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    private static void CreateItems(SqlChangeLogBuilder log)
        => log.ChangeSet("items").Sql("CREATE TABLE items (Id INT PRIMARY KEY)");

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should finish an interrupted return to an earlier text with rollback enabled")]
    public async Task BuildAsync_InterruptedRerunWithRollback_ShouldResumeWithoutUndoingThePreviousEdit()
    {
        // Arrange
        const string original = "INSERT INTO items VALUES (1); INSERT INTO items VALUES (2)";
        const string edited = "INSERT INTO items VALUES (3)";
        static void Declare(SqlChangeLogBuilder log, string sql)
        {
            log.ChangeSet("items").Sql(initialItems);
            log.ChangeSet("s").RunOnChange().Sql(sql);
        }
        await using (var first = await ApplyAsync(log => Declare(log, original))) { }
        await using (var second = await ApplyAsync(log => Declare(log, edited))) { }
        var older = Builder().AddDatabase("app", db => db.Script("before-rerun", "SELECT 1")
            .ChangeLog(log => Declare(log, original)));
        using var cancellation = new CancellationTokenSource();
        using (new CancelAfterScript("before-rerun", cancellation, afterNextCommit: true))
        {
            await Should.ThrowAsync<OperationCanceledException>(async () => await older.BuildAsync(cancellation.Token));
        }
        await using (var stopped = await Builder().BuildAsync())
        { (await ValuesAsync(stopped, itemIds)).ShouldBe([1, 1, 2, 3]); }

        // Act
        await using var resumed = await ApplyAsync(log =>
        {
            Declare(log, original);
            log.AllowRollback();
        });

        // Assert
        (await ValuesAsync(resumed, itemIds)).ShouldBe([1, 1, 2, 2, 3]);
        (await ValuesAsync(resumed, "SELECT run, outcome, body FROM dbo.__cohesion_changes WHERE id = 's' ORDER BY position"))
            .ShouldBe([1L, "Applied", original, 2L, "Reapplied", edited, 3L, "Reapplied", original]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should resume with the original ID and run before a new earlier change")]
    public async Task BuildAsync_InterruptedAfterFirstStatement_ShouldResumeBeforeAnEarlierAddition()
    {
        // Arrange
        const string batch = "INSERT INTO items VALUES (1); INSERT INTO items VALUES (2)";
        static void Load(SqlChangeLogBuilder log)
        {
            CreateItems(log);
            log.ChangeSet("Load.1").Sql(batch);
        }
        await using (var seed = await ApplyAsync(CreateItems))
        { await ExecuteAsync(seed, "INSERT INTO items VALUES (2)"); }
        var failed = await Should.ThrowAsync<SqlScriptException>(() => ApplyAsync(Load));

        // Act
        var verify = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(Load, SqlProvisioningMode.Verify));
        var missing = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(CreateItems));
        var missingVerify = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(CreateItems, SqlProvisioningMode.Verify));
        var changed = await Should.ThrowAsync<SqlScriptException>(() => ApplyAsync(log =>
        {
            CreateItems(log);
            // Even a change with the same normalized checksum changes the script bytes.
            log.ChangeSet("Load.1").Sql(batch + " ");
        }));

        // Assert
        failed.Message.ShouldContain("Script 'cl1.2.apply.Load.1', statement 2 failed.", Case.Sensitive);
        failed.InnerException.ShouldBeOfType<SqlConstraintViolationException>();
        verify.Diagnostics[0].Code.ShouldBe("CS03202");
        verify.Message.ShouldContain("Change set 'Load.1' was interrupted. Finish it in Apply mode with the original declaration.");
        missing.Diagnostics[0].Code.ShouldBe("CS03202");
        missing.Message.ShouldContain("Change set 'Load.1' started but did not finish. It is missing from this program's change log. " +
            "The program that declares it must finish it first. Start that program in Apply mode.", Case.Sensitive);
        missingVerify.Message.ShouldBe(missing.Message);
        changed.Diagnostics[0].Code.ShouldBe("CS03201");
        changed.Message.ShouldContain("cl1.2.apply.Load.1", Case.Sensitive);
        await using (var repair = await Builder().AddDatabase("app").BuildAsync(CancellationToken.None))
        {
            (await ValuesAsync(repair, "SELECT Id FROM items ORDER BY Id")).ShouldBe([1, 2]);
            (await ValuesAsync(repair, "SELECT id FROM dbo.__cohesion_changes")).ShouldBe(["items"]);
            await ExecuteAsync(repair, "DELETE FROM items WHERE Id = 2");
        }
        await using var resumed = await ApplyAsync(log =>
        {
            CreateItems(log);
            log.ChangeSet("added").Sql("INSERT INTO items VALUES (3)");
            log.ChangeSet("load.1").Sql(batch);
        });
        (await ValuesAsync(resumed, "SELECT Id FROM items ORDER BY Id")).ShouldBe([1, 2, 3]);
        (await ValuesAsync(resumed, recordedIds)).ShouldBe(["items", "Load.1", "added"]);
        (await ValuesAsync(resumed, recordedRuns)).ShouldBe([1L, 2L, 3L]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should identify interrupted log table creation in Verify")]
    public async Task BuildAsync_InterruptedLogTable_ShouldExplainHowToFinishCreation()
    {
        // Arrange
        await using (var seed = await Builder().AddDatabase("app").BuildAsync(CancellationToken.None))
        { await ExecuteAsync(seed, "CREATE VIEW dbo.__cohesion_changes AS SELECT 1 AS id"); }
        await Should.ThrowAsync<DatabaseException>(() => ApplyAsync(CreateItems));

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(CreateItems, SqlProvisioningMode.Verify));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03202");
        error.Message.ShouldContain("Creation of the change log table 'dbo.__cohesion_changes' was interrupted. " +
            "Start in Apply mode to finish creating it.", Case.Sensitive);
        error.Message.ShouldNotContain("cl1.log");
        await using (var repair = await Builder().AddDatabase("app").BuildAsync(CancellationToken.None))
        { await ExecuteAsync(repair, "DROP VIEW dbo.__cohesion_changes"); }
        await using var resumed = await ApplyAsync(CreateItems);
        (await ValuesAsync(resumed, recordedIds)).ShouldBe(["items"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should resume with the same outcome before or after the history INSERT commits")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_InterruptedAtLogInsert_ShouldSupplyIdenticalScriptWithOrWithoutRow(bool reapply)
    {
        // Arrange
        // Allow two rehearsal inserts. A duplicate on the real database still fails the row assertions.
        static void Items(SqlChangeLogBuilder log) => log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)");
        await using (var seed = await ApplyAsync(log =>
        {
            Items(log);
            if (reapply) { log.ChangeSet("load").Sql("INSERT INTO items VALUES (1)").RunOnChange(); }
        })) { }
        await using (var blocked = await Builder().AddDatabase("app", db => db.Script("block",
            "ALTER TABLE dbo.__cohesion_changes ADD CONSTRAINT block_log CHECK (run < 2)")).BuildAsync()) { }
        static void Load(SqlChangeLogBuilder log)
        {
            Items(log);
            log.ChangeSet("load").Sql("INSERT INTO items VALUES (2)").RunOnChange();
        }
        var failed = await Should.ThrowAsync<SqlScriptException>(() => ApplyAsync(Load));
        failed.Message.ShouldContain("Script 'cl1.2.apply.load', statement 2 failed.", Case.Sensitive);
        failed.InnerException.ShouldBeOfType<SqlConstraintViolationException>().ConstraintName.ShouldBe("block_log");

        // Act
        await using (var engine = await Builder().BuildAsync())
        {
            (await ValuesAsync(engine, "SELECT Id FROM items WHERE Id = 2")).ShouldBe([2]);
            (await ValuesAsync(engine, "SELECT id FROM dbo.__cohesion_changes WHERE run = 2")).ShouldBeEmpty();
        }

        // Only the history INSERT remains. Cancel after its data transaction commits,
        // before the engine can advance the catalog receipt.
        using var cancellation = new CancellationTokenSource();
        var repair = Builder().AddDatabase("app", db => db
            .Script("repair", "ALTER TABLE dbo.__cohesion_changes DROP CONSTRAINT block_log")
            .ChangeLog(Load));
        using (new CancelAfterScript("repair", cancellation, afterNextCommit: true))
        {
            await Should.ThrowAsync<OperationCanceledException>(async () => await repair.BuildAsync(cancellation.Token));
        }

        // Assert
        cancellation.IsCancellationRequested.ShouldBeTrue();
        const string outcomes = "SELECT outcome FROM dbo.__cohesion_changes WHERE run = 2";
        string expected = reapply ? "Reapplied" : "Applied";
        await using (var interrupted = await Builder().BuildAsync())
        { (await ValuesAsync(interrupted, outcomes)).ShouldBe([expected]); }
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(Load, SqlProvisioningMode.Verify));
        error.Diagnostics[0].Code.ShouldBe("CS03202");
        error.Message.ShouldContain("load");
        await using (var resumed = await ApplyAsync(Load))
        { (await ValuesAsync(resumed, outcomes)).ShouldBe([expected]); }
        await using var verified = await ApplyAsync(Load, SqlProvisioningMode.Verify);
        (await ValuesAsync(verified, "SELECT Id FROM items WHERE Id = 2")).ShouldBe([2]);
    }
}
