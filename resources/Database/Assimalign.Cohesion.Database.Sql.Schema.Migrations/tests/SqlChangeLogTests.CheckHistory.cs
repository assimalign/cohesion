using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should replace an interrupted check with a new run when the row is absent")]
    public async Task BuildAsync_CheckInterruptedBeforeInsert_ShouldLeaveTheOldReceiptAndWriteANewCheck()
    {
        // Arrange
        static void Users(SqlChangeLogBuilder log) => log.ChangeSet("users").Sql("CREATE TABLE Users (Id INT)");
        var declaration = SqlSchema.Create("app", db => db.Schema(s => s.Table("Users", t => t.Column("Id").IntType())));
        string digest = declaration.Compile().Hash;
        await using (var first = await ApplyAsync(Users)) { }
        var blocked = Builder().AddDatabase("app", db => db
            .Script("block", "ALTER TABLE dbo.__cohesion_changes ADD CONSTRAINT block_check CHECK (outcome <> 'Checked')")
            .Schema(declaration).ChangeLog(Users));
        var error = await Should.ThrowAsync<SqlScriptException>(async () => await blocked.BuildAsync(CancellationToken.None));
        error.Message.ShouldContain($"cl1.2.check.{digest}", Case.Sensitive);

        // Act
        await using (var resumed = await Builder().AddDatabase("app", db => db
            .Script("repair", "ALTER TABLE dbo.__cohesion_changes DROP CONSTRAINT block_check")
            .Schema(declaration).ChangeLog(Users)).BuildAsync(CancellationToken.None))
        {
            (await ValuesAsync(resumed, recordedRuns)).ShouldBe([1L, 3L]);
        }

        // Assert
        await using var current = await Builder().AddDatabase("app", db => db
            .Scripts((_, receipts, _) =>
            {
                receipts.Single(r => r.Name == $"cl1.2.check.{digest}").IsComplete.ShouldBeFalse();
                receipts.Single(r => r.Name == $"cl1.3.check.{digest}").IsComplete.ShouldBeTrue();
                return new([]);
            })
            .ChangeLog(Users).Schema(declaration)).BuildAsync(CancellationToken.None);
        (await ValuesAsync(current, outcomes)).ShouldBe(["Applied", "Checked"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should require one matching row for each complete check")]
    [InlineData("DELETE FROM dbo.__cohesion_changes WHERE outcome = 'Checked'")]
    [InlineData("UPDATE dbo.__cohesion_changes SET run = 2 WHERE outcome = 'Checked'")]
    [InlineData("UPDATE dbo.__cohesion_changes SET schema_digest = NULL WHERE outcome = 'Checked'")]
    [InlineData("UPDATE dbo.__cohesion_changes SET checksum = NULL WHERE outcome = 'Checked'")]
    [InlineData("""
        INSERT INTO dbo.__cohesion_changes (position, run, id, checksum, outcome, applied_at, schema_digest)
        SELECT 3, run, id, checksum, outcome, applied_at, schema_digest FROM dbo.__cohesion_changes WHERE outcome = 'Checked'
        """)]
    public async Task BuildAsync_CheckHistoryDamaged_ShouldRefuseEvenWithoutADeclaration(string tamper)
    {
        // Arrange
        static void Log(SqlChangeLogBuilder log) => log.ChangeSet("schema").Sql("CREATE TABLE Items (Id INT)");
        await using (var first = await Builder().AddDatabase("app", db => db
            .ChangeLog(Log).Schema(s => s.Table("Items", t => t.Column("Id").IntType()))).BuildAsync(CancellationToken.None))
        { await ExecuteAsync(first, tamper); }

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(Log));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03201");
    }
}
