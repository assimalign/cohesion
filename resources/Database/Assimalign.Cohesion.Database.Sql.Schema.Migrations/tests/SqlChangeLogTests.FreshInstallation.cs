using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    private static void DeclarePhoneView(SqlChangeLogBuilder log, bool withPhone, bool storeRollback = true)
    {
        log.ChangeSet("users").Sql("CREATE TABLE Users (Id INT)");
        if (withPhone)
        {
            log.ChangeSet("phone").Sql("ALTER TABLE Users ADD COLUMN Phone TEXT")
                .Rollback("ALTER TABLE Users DROP COLUMN Phone");
        }
        var view = log.ChangeSet("view").RunOnChange().Sql(withPhone
            ? "CREATE OR REPLACE VIEW V AS SELECT Id, Phone FROM Users"
            : "CREATE OR REPLACE VIEW V AS SELECT Id FROM Users");
        if (storeRollback) { view.Rollback("DROP VIEW V"); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should leave a newer installation's trailing view alone and refuse new changes")]
    public async Task BuildAsync_FreshInstallation_ShouldKeepTheViewOnRepeatedOlderStarts()
    {
        // Arrange
        List<object?> history;
        await using (var newer = await ApplyAsync(log => DeclarePhoneView(log, withPhone: true)))
        {
            await ExecuteAsync(newer, "INSERT INTO Users VALUES (7, '555')");
            history = await ValuesAsync(newer, allRows);
        }

        // Act
        for (int start = 0; start < 2; start++)
        {
            await using var older = await ApplyAsync(log => DeclarePhoneView(log, withPhone: false));
            (await ValuesAsync(older, allRows)).ShouldBe(history);
            (await ValuesAsync(older, "SELECT * FROM V")).ShouldBe([7, "555"]);
        }
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
        {
            DeclarePhoneView(log, withPhone: false);
            log.ChangeSet("fix").Sql("DELETE FROM Users");
        }));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
        error.Message.ShouldBe(logFailure + "Change set 'phone' ran on this database, but this log does not have it, " +
            "and change set 'fix' comes after it. Restore 'phone' to the log before 'fix'.");
        await using var unchanged = await Builder().BuildAsync(CancellationToken.None);
        (await ValuesAsync(unchanged, allRows)).ShouldBe(history);
        (await ValuesAsync(unchanged, "SELECT * FROM V")).ShouldBe([7, "555"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should remove the only view execution and apply the older view as a first run")]
    public async Task BuildAsync_FreshInstallationWithRollback_ShouldRecreateTheViewThenAllowUpgrade()
    {
        // Arrange
        static void RollBack(SqlChangeLogBuilder log)
        {
            DeclarePhoneView(log, withPhone: false);
            log.AllowRollback();
        }
        await using (var newer = await ApplyAsync(log => DeclarePhoneView(log, withPhone: true)))
        { await ExecuteAsync(newer, "INSERT INTO Users VALUES (7, '555')"); }

        // Act
        var drift = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(RollBack, SqlProvisioningMode.Verify));
        drift.Diagnostics[0].Code.ShouldBe("CS03103");
        drift.Message.ShouldBe(logFailure + "Verify found pending changes. Apply would undo view, phone. Apply would run view.");
        await using (var older = await ApplyAsync(RollBack))
        {
            (await ValuesAsync(older, "SELECT * FROM Users")).ShouldBe([7]);
            (await ValuesAsync(older, "SELECT * FROM V")).ShouldBe([7]);
            (await ValuesAsync(older, "SELECT id, outcome, body FROM dbo.__cohesion_changes WHERE run = 2 ORDER BY position"))
                .ShouldBe(["view", "RolledBack", "DROP VIEW V", "phone", "RolledBack", "ALTER TABLE Users DROP COLUMN Phone",
                    "view", "Applied", "CREATE OR REPLACE VIEW V AS SELECT Id FROM Users"]);
        }
        await using var upgraded = await ApplyAsync(log => DeclarePhoneView(log, withPhone: true));

        // Assert
        (await ValuesAsync(upgraded, "SELECT * FROM V")).ShouldBe([7, null]);
        (await ValuesAsync(upgraded, "SELECT id, outcome FROM dbo.__cohesion_changes WHERE run = 3 ORDER BY position"))
            .ShouldBe(["phone", "Applied", "view", "Reapplied"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should require stored rollback SQL for a view with no earlier execution")]
    [InlineData(SqlProvisioningMode.Apply)]
    [InlineData(SqlProvisioningMode.Verify)]
    public async Task BuildAsync_FreshInstallationWithoutViewRollback_ShouldRefuseBeforeDroppingTheColumn(SqlProvisioningMode mode)
    {
        // Arrange
        await using (var newer = await ApplyAsync(log => DeclarePhoneView(log, withPhone: true, storeRollback: false)))
        { await ExecuteAsync(newer, "INSERT INTO Users VALUES (7, '555')"); }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
        {
            DeclarePhoneView(log, withPhone: false);
            log.AllowRollback();
        }, mode));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03105");
        error.Message.ShouldBe(logFailure + "Cannot roll back. No rollback SQL is stored for: view.");
        await using var unchanged = await Builder().BuildAsync(CancellationToken.None);
        (await ValuesAsync(unchanged, recordedIds)).ShouldBe(["users", "phone", "view"]);
        (await ValuesAsync(unchanged, "SELECT * FROM V")).ShouldBe([7, "555"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should name the first non-repeatable change after a gap")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_FreshInstallationWithLaterTable_ShouldStillRefuseTheGap(bool rollback)
    {
        // Arrange
        static void Declare(SqlChangeLogBuilder log, bool withPhone)
        {
            DeclarePhoneView(log, withPhone);
            log.ChangeSet("items").Sql(initialItems);
        }
        await using (var newer = await ApplyAsync(log => Declare(log, true))) { }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
        {
            Declare(log, false);
            if (rollback) { log.AllowRollback(); }
        }));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
        error.Message.ShouldBe(logFailure + "Change set 'phone' ran on this database, but this log does not have it, " +
            "and change set 'items' comes after it. Restore 'phone' to the log before 'items'.");
        await using var unchanged = await Builder().BuildAsync(CancellationToken.None);
        (await ValuesAsync(unchanged, recordedIds)).ShouldBe(["users", "phone", "view", "items"]);
        (await ValuesAsync(unchanged, viewColumns)).ShouldBe(["Id", "Phone"]);
    }
}
