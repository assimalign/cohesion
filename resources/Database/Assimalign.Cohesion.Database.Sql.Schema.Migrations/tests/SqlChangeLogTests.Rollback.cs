using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should free a rolled back ID for the same or different SQL")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task BuildAsync_RollbackOnlyChange_ShouldLetTheNameStartAgain(int next)
    {
        // Arrange
        const string drop = "DROP TABLE items -- Ada's table";
        static void Declare(SqlChangeLogBuilder log, int value) => log.ChangeSet("Ada's.v1")
            .Sql($"{initialItems}; INSERT INTO items VALUES ({value})")
            .Author("O'Brien").Comment("First release").Rollback(drop);
        await using (var first = await ApplyAsync(log => Declare(log, 1)))
        { (await ValuesAsync(first, itemIds)).ShouldBe([1]); }

        // Act
        await using (var empty = await ApplyAsync(log => log.AllowRollback()))
        {
            (await ValuesAsync(empty, tables)).ShouldBe(["__cohesion_changes"]);
            (await ValuesAsync(empty, "SELECT position, run, id, author, comment, checksum, outcome, schema_digest, body, rollback_body " +
                "FROM dbo.__cohesion_changes WHERE position = 2")).ShouldBe(
                [2L, 2L, "Ada's.v1", null, null, SqlChangeChecksum.Compute(drop), "RolledBack", null, drop, null]);
        }
        await using (var again = await ApplyAsync(log => Declare(log, next)))
        { (await ValuesAsync(again, itemIds)).ShouldBe([next]); }
        await using var rolledBack = await ApplyAsync(log => log.AllowRollback());

        // Assert
        (await ValuesAsync(rolledBack, tables)).ShouldBe(["__cohesion_changes"]);
        (await ValuesAsync(rolledBack, recordedRuns)).ShouldBe([1L, 2L, 3L, 4L]);
        (await ValuesAsync(rolledBack, outcomes)).ShouldBe(["Applied", "RolledBack", "Applied", "RolledBack"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should validate and undo changes to a table even after its column was renamed and the table dropped")]
    public async Task BuildAsync_RollbackSeveralChanges_ShouldUndoInReverseExecutionOrder()
    {
        // Arrange
        const string create = "CREATE TABLE staging (Id INT)";
        const string add = "ALTER TABLE staging ADD COLUMN Note TEXT";
        const string rename = "ALTER TABLE staging RENAME COLUMN Note TO Label";
        const string drop = "DROP TABLE staging";
        await using (var newer = await ApplyAsync(log =>
        {
            CreateItems(log);
            log.ChangeSet("stage").Sql(create).Rollback(drop);
            log.ChangeSet("add").Sql(add).Rollback("ALTER TABLE staging DROP COLUMN Note");
            log.ChangeSet("rename").Sql(rename).Rollback("ALTER TABLE staging RENAME COLUMN Label TO Note");
            log.ChangeSet("drop").Sql(drop).Rollback("CREATE TABLE staging (Id INT, Label TEXT)");
        }))
        { await ExecuteAsync(newer, "INSERT INTO items VALUES (42)"); }

        // Act
        await using var older = await ApplyAsync(log =>
        {
            CreateItems(log);
            log.AllowRollback();
        });

        // Assert
        (await ValuesAsync(older, itemIds)).ShouldBe([42]);
        (await ValuesAsync(older, tables)).ShouldBe(["items", "__cohesion_changes"], ignoreOrder: true);
        (await ValuesAsync(older, recordedIds)).ShouldBe(["items", "stage", "add", "rename", "drop", "drop", "rename", "add", "stage"]);
        (await ValuesAsync(older, "SELECT run, outcome FROM dbo.__cohesion_changes WHERE position > 5 ORDER BY position"))
            .ShouldBe([2L, "RolledBack", 2L, "RolledBack", 2L, "RolledBack", 2L, "RolledBack"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should undo the newer release before a hotfix and let that release return")]
    public async Task BuildAsync_RollbackForHotfix_ShouldRerunTheViewAndApplyTheFixAfterUndo()
    {
        // Arrange
        const string view = "CREATE OR REPLACE VIEW V AS SELECT Id FROM items";
        static void Initial(SqlChangeLogBuilder log)
        {
            CreateItems(log);
            log.ChangeSet("v").RunOnChange().Sql(view);
        }
        static void Newer(SqlChangeLogBuilder log)
        {
            log.AllowRollback();
            CreateItems(log);
            log.ChangeSet("release").Sql("INSERT INTO items VALUES (1)").Rollback("DELETE FROM items WHERE Id = 1");
            log.ChangeSet("v").RunOnChange().Sql(view + " WHERE Id = 1");
        }
        await using (var first = await ApplyAsync(Initial)) { }
        await using (var newer = await ApplyAsync(Newer)) { }

        // Act
        await using (var fixedBuild = await ApplyAsync(log =>
        {
            log.AllowRollback();
            CreateItems(log);
            log.ChangeSet("v").RunOnChange().Sql(view + " WHERE Id = 2");
            log.ChangeSet("fix").Sql("INSERT INTO items VALUES (2)").Rollback("DELETE FROM items WHERE Id = 2");
        }))
        {
            (await ValuesAsync(fixedBuild, itemIds)).ShouldBe([2]);
            (await ValuesAsync(fixedBuild, "SELECT Id FROM V")).ShouldBe([2]);
            (await ValuesAsync(fixedBuild, "SELECT id, outcome FROM dbo.__cohesion_changes WHERE run = 3 ORDER BY position"))
                .ShouldBe(["v", "RolledBack", "release", "RolledBack", "v", "Reapplied", "fix", "Applied"]);
        }
        await using var returned = await ApplyAsync(Newer);

        // Assert
        (await ValuesAsync(returned, itemIds)).ShouldBe([1]);
        (await ValuesAsync(returned, "SELECT Id FROM V")).ShouldBe([1]);
        (await ValuesAsync(returned, "SELECT id, outcome FROM dbo.__cohesion_changes WHERE run = 4 ORDER BY position"))
            .ShouldBe(["fix", "RolledBack", "release", "Applied", "v", "Reapplied"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should undo one change of an adoption and keep the others")]
    public async Task BuildAsync_RollbackAdoptedChange_ShouldUseTheStoredSql()
    {
        // Arrange
        const string insert = "INSERT INTO items VALUES (7)";
        const string remove = "DELETE FROM items WHERE Id = 7";
        await using (var existing = await Builder().AddDatabase("app", db => db.Script("setup", initialItems)
            .Script("seed", insert)).BuildAsync(CancellationToken.None))
        { await ExecuteAsync(existing, "INSERT INTO items VALUES (8)"); }
        await using (var adopted = await ApplyAsync(log =>
        {
            log.ChangeSet("items").Author("O'Brien").Sql(initialItems);
            log.ChangeSet("seed").Comment("Ada's row").Sql(insert).Rollback(remove);
        }))
        { (await ValuesAsync(adopted, outcomes)).ShouldBe(["Adopted", "Adopted"]); }

        // Act
        await using var older = await ApplyAsync(log =>
        {
            log.ChangeSet("items").Sql(initialItems);
            log.AllowRollback();
        });

        // Assert
        (await ValuesAsync(older, itemIds)).ShouldBe([8]);
        (await ValuesAsync(older, "SELECT id, body FROM dbo.__cohesion_changes WHERE outcome = 'RolledBack'"))
            .ShouldBe(["seed", remove]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Removing the last change and its column should restore the earlier schema and record a fresh check")]
    public async Task BuildAsync_RollbackWithSchema_ShouldCheckTheShorterLogAgainOnlyOnce()
    {
        // Arrange
        SqlDatabaseEngineBuilder Development(bool withNote) => Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(log =>
            {
                log.AllowRollback();
                log.ChangeSet("items").Sql(initialItems);
                if (withNote)
                {
                    log.ChangeSet("note").Sql("ALTER TABLE items ADD COLUMN Note TEXT")
                        .Rollback("ALTER TABLE items DROP COLUMN Note");
                }
            });
            db.Schema(s => s.Table("items", t =>
            {
                t.Column("Id").IntType();
                if (withNote) { t.Column("Note").TextType(); }
            }));
        });
        await using (var initial = await Development(false).BuildAsync(CancellationToken.None)) { }
        await using (var edited = await Development(true).BuildAsync(CancellationToken.None))
        { await ExecuteAsync(edited, "INSERT INTO items VALUES (1, 'temporary')"); }

        // Act
        List<object?> history;
        await using (var removed = await Development(false).BuildAsync(CancellationToken.None))
        { history = await ValuesAsync(removed, allRows); }
        await using var restarted = await Development(false).BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(restarted, allRows)).ShouldBe(history);
        (await ValuesAsync(restarted, "SELECT * FROM items")).ShouldBe([1]);
        (await ValuesAsync(restarted, outcomes)).ShouldBe(["Applied", "Checked", "Applied", "Checked", "RolledBack", "Checked"]);
        var hashes = await ValuesAsync(restarted, digests);
        hashes[5].ShouldBe(hashes[1]);
        hashes[5].ShouldNotBe(hashes[3]);
    }
}
