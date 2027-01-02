using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Scripts: Should validate and skip completed scripts after a rename, alteration and drop")]
    public async Task Scripts_ObjectsChangedSinceApply_ShouldCheckReceiptsWithoutRunningAgain()
    {
        // Arrange
        // The engine forbids renaming a table a script created. A script can
        // still have an ALTER receipt for a table that was later renamed.
        await using (var existing = await Builder().AddDatabase("app").BuildAsync())
        { await ExecuteAsync(existing, "CREATE TABLE legacy (Id INT)"); }
        var original = SqlChangeLogHistory.Render(new SqlChangeStep(1, SqlChangeOutcome.Applied,
            new SqlChangeSet("items", null, null, "CREATE TABLE items (Id INT); CREATE TABLE old_items (Id INT); " +
                "ALTER TABLE legacy ADD COLUMN Label TEXT",
                "DROP TABLE items", false)));
        await using (var seed = await Builder().AddDatabase("app", db => db
            .Script(SqlChangeLogHistory.CreateTableScript, SqlChangeLogHistory.CreateTable)
            .Script(original.Name, original.Sql)
            .Script("later", "ALTER TABLE legacy RENAME TO renamed; ALTER TABLE items RENAME COLUMN Id TO Number; " +
                "ALTER TABLE items ADD COLUMN Label TEXT; DROP TABLE old_items")).BuildAsync()) { }

        // Act
        await using var checkedAgain = await Builder().AddDatabase("app", db => db
            .Scripts((_, _, _) => new([original]))).BuildAsync();

        // Assert
        (await ValuesAsync(checkedAgain, recordedIds)).ShouldBe(["items"]);
        (await ValuesAsync(checkedAgain, tables)).ShouldBe(["__cohesion_changes", "items", "renamed"], ignoreOrder: true);
        (await ValuesAsync(checkedAgain, "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS " +
            "WHERE TABLE_NAME = 'items' ORDER BY ORDINAL_POSITION")).ShouldBe(["Number", "Label"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should check stored SQL against whole original scripts before even an earlier script runs")]
    [InlineData("rollback_body", "cl1.2.apply.patch")]
    [InlineData("body", "cl1.1.apply.v")]
    [InlineData("adoption", "cl1.1.adopt.2")]
    [InlineData("metadata", "cl1.1.adopt.2")]
    public async Task BuildAsync_EditedUndoSource_ShouldRefuseBeforeAnyWrite(string edit, string receipt)
    {
        // Arrange
        const string view = "CREATE OR REPLACE VIEW V AS SELECT Id FROM items";
        static void Initial(SqlChangeLogBuilder log)
        {
            CreateItems(log);
            log.ChangeSet("v").Sql(view).RunOnChange();
        }
        if (edit is "adoption" or "metadata")
        {
            await using var existing = await Builder().AddDatabase("app", db =>
                db.Script("setup", "CREATE TABLE items (Id INT PRIMARY KEY); " + view)).BuildAsync();
        }
        await using (var original = await ApplyAsync(Initial)) { }
        await using (var newer = await ApplyAsync(log =>
        {
            CreateItems(log);
            log.ChangeSet("patch").Sql("INSERT INTO items VALUES (1)").Rollback("DELETE FROM items");
            log.ChangeSet("v").Sql(view + " WHERE Id > 0").RunOnChange();
        }))
        {
            string update = edit switch
            {
                "rollback_body" => "rollback_body = 'DELETE FROM items; DROP VIEW V' WHERE id = 'patch'",
                "metadata" => "author = 'Mallory' WHERE id = 'items'",
                _ => $"body = 'DELETE FROM items; {view}' WHERE id = 'v' AND run = 1"
            };
            await ExecuteAsync(newer, "UPDATE dbo.__cohesion_changes SET " + update);
        }

        // Act
        var error = await Should.ThrowAsync<SqlScriptException>(async () =>
            await Builder().AddDatabase("app", db => db.Script("before", "DELETE FROM items").ChangeLog(log =>
            {
                Initial(log);
                log.AllowRollback();
            })).BuildAsync());

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
        error.Message.ShouldBe($"CS03201: Declared script '{receipt}' has a different body from its recorded SHA-256. " +
            "Use a new name for forward-only changes.");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, "SELECT Id FROM V")).ShouldBe([1]);
        (await ValuesAsync(reopened, recordedIds)).ShouldBe(["items", "v", "patch", "v"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse a missing, doubled or mismatched rollback row")]
    [InlineData("DELETE FROM dbo.__cohesion_changes WHERE run = 2", "cl1.2.undo.1.items")]
    [InlineData("UPDATE dbo.__cohesion_changes SET outcome = 'Applied' WHERE run = 2", "items")]
    [InlineData("UPDATE dbo.__cohesion_changes SET position = 5 WHERE run = 1", "items")]
    [InlineData("UPDATE dbo.__cohesion_changes SET id = 'ITEMS' WHERE run = 1", "ITEMS")]
    [InlineData("INSERT INTO dbo.__cohesion_changes (position, run, id, checksum, outcome, applied_at, body) " +
        "SELECT 3, run, id, checksum, outcome, applied_at, body FROM dbo.__cohesion_changes WHERE run = 2", "items")]
    public async Task BuildAsync_DamagedRollbackHistory_ShouldRequireExactMatches(string tamper, string name)
    {
        // Arrange
        await using (var first = await ApplyAsync(log => log.ChangeSet("items").Sql(initialItems).Rollback("DROP TABLE items"))) { }
        await using (var earlier = await ApplyAsync(log => log.AllowRollback())) { await ExecuteAsync(earlier, tamper); }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(CreateItems));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
        error.Message.ShouldBe(logFailure + $"Invalid change history for '{name}'. Check the run and ID in dbo.__cohesion_changes " +
            "and the matching script receipt.");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldBe(["__cohesion_changes"]);
    }
}
