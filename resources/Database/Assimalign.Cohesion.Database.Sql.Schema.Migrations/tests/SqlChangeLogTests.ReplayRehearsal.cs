using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should record a comment-only rollback without reversing the corrected data")]
    [InlineData("-- Nothing to undo.")]
    [InlineData("/* Keep the corrected rows. */")]
    public async Task BuildAsync_CommentOnlyRollback_ShouldKeepDataAndUndoEarlierChanges(string comment)
    {
        // Arrange
        static void Items(SqlChangeLogBuilder log) =>
            log.ChangeSet("items").Sql("CREATE TABLE items (Id INT); INSERT INTO items VALUES (1)");
        await using (var first = await ApplyAsync(log =>
        {
            Items(log);
            log.ChangeSet("extra").Sql("CREATE TABLE extra (Id INT)").Rollback("DROP TABLE extra");
            log.ChangeSet("correction").Sql("UPDATE items SET Id = 2").Rollback(comment);
        })) { }

        // Act
        await using var older = await ApplyAsync(log =>
        {
            Items(log);
            log.AllowRollback();
        });

        // Assert
        (await ValuesAsync(older, tables)).ShouldNotContain("extra");
        (await ValuesAsync(older, "SELECT Id FROM items")).ShouldBe([2]);
        (await ValuesAsync(older, "SELECT id, body, checksum FROM dbo.__cohesion_changes WHERE outcome = 'RolledBack' ORDER BY position"))
            .ShouldBe(["correction", comment, SqlChangeChecksum.Compute(comment), "extra", "DROP TABLE extra", SqlChangeChecksum.Compute("DROP TABLE extra")]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should check rollback boundaries before creating the log")]
    [InlineData("DROP TABLE items; /* unfinished")]
    [InlineData("DELETE FROM items WHERE Id = 'unfinished")]
    public async Task BuildAsync_UnterminatedRollbackSql_ShouldProtectTheHistoryInsert(string sql)
    {
        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
            log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)").Rollback(sql)));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03101");
        error.Message.ShouldBe(logFailure + "The rollback SQL of change set 'items' must leave the final history INSERT intact. " +
            "Check for an open quote or comment.");
        await CheckUntouchedAsync();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should distinguish a failed rollback from a failed reapplication")]
    [InlineData("CREATE VIEW V AS SELECT Id FROM items", "The rollback SQL of change set 'v' failed.", "v (rollback)")]
    [InlineData("DELETE FROM items", "Change set 'v' cannot run again after its rollback SQL.", "v (after rollback)")]
    public async Task BuildAsync_RollbackOrReapplicationFails_ShouldIdentifyTheFailedScript(string rollback, string message, string script)
    {
        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
        {
            CreateItems(log);
            log.ChangeSet("v").Sql("CREATE VIEW V AS SELECT Id FROM items").Rollback(rollback);
        }));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03033");
        error.Message.ShouldBe(logFailure + message +
            $" CS03033: Script '{script}', statement 1 failed. A relation with this view name already exists.");
        await CheckUntouchedAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should repeat, roll back and reapply before rehearsing the next change")]
    public async Task BuildAsync_RepeatableRollback_ShouldTryEveryScriptInOrderAndRunTheChangeOnlyOnce()
    {
        // Arrange
        await using (var empty = await Builder().AddDatabase("app").BuildAsync(CancellationToken.None)) { }
        var source = EventSource.GetSources().Single(s => s.Name == "Assimalign.Cohesion.Database.Sql");
        using var scripts = new EventSourceRecorder(source, EventLevel.Informational);

        // Act
        await using var applied = await ApplyAsync(log =>
        {
            CreateItems(log);
            log.ChangeSet("v").Sql("CREATE OR REPLACE VIEW V AS SELECT Id FROM items").RunOnChange().Rollback("DROP VIEW V");
            log.ChangeSet("read").Sql("SELECT Id FROM V");
        });

        // Assert
        scripts.Events.Where(e => e.EventName == "ScriptApplied").Select(e => e.Payload![2]).ShouldBe(
            ["items", "v", "v (repeat)", "v (rollback)", "v (after rollback)", "read",
                "cl1.log", "cl1.1.apply.items", "cl1.1.apply.v", "cl1.1.apply.read"]);
        (await ValuesAsync(applied, recordedIds)).ShouldBe(["items", "v", "read"]);
    }
}
