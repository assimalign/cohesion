using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should name at most ten changes that have no rollback before undoing any")]
    [InlineData(SqlProvisioningMode.Apply, 10)]
    [InlineData(SqlProvisioningMode.Apply, 11)]
    [InlineData(SqlProvisioningMode.Verify, 11)]
    public async Task BuildAsync_MissingRollbackSql_ShouldLeaveEvenTheNewestChangeInPlace(SqlProvisioningMode mode, int count)
    {
        // Arrange
        List<object?> history;
        await using (var newer = await ApplyAsync(log =>
        {
            CreateItems(log);
            for (int i = 1; i <= count; i++) { log.ChangeSet($"step{i}").Sql($"INSERT INTO items VALUES ({i})"); }
            log.ChangeSet("last").Sql(initialExtras).Rollback("DROP TABLE extras");
        }))
        { history = await ValuesAsync(newer, allRows); }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
        {
            CreateItems(log);
            log.AllowRollback();
        }, mode));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03105");
        error.Message.ShouldBe(logFailure + "Cannot roll back. No rollback SQL is stored for: " + (count == 10
            ? "step10, step9, step8, step7, step6, step5, step4, step3, step2, step1."
            : "step11, step10, step9, step8, step7, step6, step5, step4, step3, step2, and more."));
        await using var unchanged = await Builder().BuildAsync();
        (await ValuesAsync(unchanged, allRows)).ShouldBe(history);
        (await ValuesAsync(unchanged, tables)).ShouldContain("extras");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse a gap even when the missing change has rollback SQL")]
    [InlineData(SqlProvisioningMode.Apply)]
    [InlineData(SqlProvisioningMode.Verify)]
    public async Task BuildAsync_GapWithRollbackAllowed_ShouldKeepBothTables(SqlProvisioningMode mode)
    {
        // Arrange
        await using (var newer = await ApplyAsync(log =>
        {
            log.ChangeSet("extras").Sql(initialExtras).Rollback("DROP TABLE extras");
            CreateItems(log);
        })) { }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
        {
            CreateItems(log);
            log.AllowRollback();
        }, mode));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
        error.Message.ShouldBe(logFailure + "Change set 'extras' ran on this database, but this log does not have it, " +
            "and change set 'items' comes after it. Restore 'extras' to the log before 'items'.");
        await using var unchanged = await Builder().BuildAsync();
        (await ValuesAsync(unchanged, recordedIds)).ShouldBe(["extras", "items"]);
        (await ValuesAsync(unchanged, tables)).ShouldBe(["items", "extras", "__cohesion_changes"], ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should finish even a declared interrupted rerun before allowing rollback")]
    public async Task BuildAsync_InterruptedApplyWithNewerChanges_ShouldRequireCompletionFirst()
    {
        // Arrange
        static void Declare(SqlChangeLogBuilder log, bool newer, int id)
        {
            CreateItems(log);
            if (newer) { log.ChangeSet("extras").Sql(initialExtras).Rollback("DROP TABLE extras"); }
            log.ChangeSet("load").RunOnChange().Sql($"UPDATE items SET Id = {id} WHERE Id = 1");
            log.AllowRollback();
        }
        await using (var first = await ApplyAsync(log => Declare(log, false, 1)))
        { await ExecuteAsync(first, "INSERT INTO items VALUES (1), (2)"); }
        await Should.ThrowAsync<SqlScriptException>(() => ApplyAsync(log => Declare(log, true, 2)));

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log => Declare(log, false, 2)));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03202");
        error.Message.ShouldBe(logFailure + "Change set 'load' was interrupted. Finish it in Apply mode with the original declaration.");
        await using (var unchanged = await Builder().BuildAsync())
        {
            (await ValuesAsync(unchanged, recordedIds)).ShouldBe(["items", "load", "extras"]);
            (await ValuesAsync(unchanged, tables)).ShouldContain("extras");
            (await ValuesAsync(unchanged, itemIds)).ShouldBe([1, 2]);
            await ExecuteAsync(unchanged, "DELETE FROM items WHERE Id = 2");
        }
        await using var resumed = await ApplyAsync(log => Declare(log, true, 2));
        (await ValuesAsync(resumed, itemIds)).ShouldBe([2]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should stop before removing a column when the stored view cannot be restored")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_FailedRevert_ShouldPreserveTheViewAndEarlierSteps(bool dependent)
    {
        // Arrange
        void Declare(SqlChangeLogBuilder log, bool newer)
        {
            log.ChangeSet("t").Sql("CREATE TABLE T (Id INT)");
            if (newer) { log.ChangeSet("phone").Sql("ALTER TABLE T ADD COLUMN Phone TEXT").Rollback(removePhone); }
            var view = log.ChangeSet("v").RunOnChange().Sql(newer
                ? "CREATE OR REPLACE VIEW V AS SELECT Id, Phone FROM T"
                : "CREATE OR REPLACE VIEW V AS SELECT Id FROM T");
            if (dependent)
            {
                view.Rollback("DROP VIEW V");
                log.ChangeSet("w").Sql("CREATE VIEW W AS SELECT Id FROM V");
            }
            if (newer) { log.ChangeSet("extras").Sql(initialExtras).Rollback("DROP TABLE extras"); }
            log.AllowRollback();
        }
        await using (var first = await ApplyAsync(log => Declare(log, false))) { }
        List<object?> history;
        await using (var upgraded = await ApplyAsync(log => Declare(log, true))) { history = await ValuesAsync(upgraded, allRows); }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log => Declare(log, false)));

        // Assert
        error.Diagnostics[0].Code.ShouldBe(dependent ? "CS03302" : "CS03033");
        error.Message.ShouldBe(logFailure + "Cannot roll back change set 'v'. " + (dependent
            ? "CS03302: Script 'cl1.3.undo.5.v', statement 1 failed. " +
                "Cannot drop 'dbo.V' because other objects depend on it: view 'dbo.W' depends on it."
            : "CS03033: Script 'cl1.3.revert.4.v', statement 1 failed. " +
                "CREATE OR REPLACE VIEW must retain existing column names, order, types, type modifiers, domains and collations; " +
                "only appended columns are allowed."));
        await using var unchanged = await Builder().BuildAsync();
        (await ValuesAsync(unchanged, viewColumns)).ShouldBe(["Id", "Phone"]);
        (await ValuesAsync(unchanged, tables)).ShouldContain("extras");
        (await ValuesAsync(unchanged, allRows)).ShouldBe(history);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should honor cancellation in recorded history before the real undo")]
    public async Task BuildAsync_CancelInReplay_ShouldLeaveTheDatabaseAlone()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        SqlDatabaseEngineBuilder Program(bool undo)
        {
            var builder = Builder();
            builder.Functions.Add(SqlScalarFunction.Create("observe_id", (int id) =>
            {
                if (undo) { calls++; cancellation.Cancel(); }
                return id;
            }));
            return builder.AddDatabase("app", db => db.ChangeLog(log =>
            {
                CreateItems(log);
                if (undo) { log.AllowRollback(); }
                else { log.ChangeSet("load").Sql("INSERT INTO items VALUES (observe_id(1))").Rollback("DELETE FROM items"); }
            }));
        }
        await using (var newer = await Program(false).BuildAsync()) { }

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await Program(true).BuildAsync(cancellation.Token));

        // Assert
        calls.ShouldBe(1);
        await using var unchanged = await Builder().BuildAsync();
        (await ValuesAsync(unchanged, itemIds)).ShouldBe([1]);
        (await ValuesAsync(unchanged, recordedIds)).ShouldBe(["items", "load"]);
    }
}
