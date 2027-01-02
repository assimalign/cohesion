using System.Globalization;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse a row or receipt without exactly one match")]
    [InlineData("DELETE FROM dbo.__cohesion_changes WHERE run = 1", "probe")]
    [InlineData("DELETE FROM dbo.__cohesion_changes WHERE run = 2", "probe")]
    [InlineData("UPDATE dbo.__cohesion_changes SET run = 1 WHERE run = 2", "probe")]
    [InlineData("""
        INSERT INTO dbo.__cohesion_changes (position, run, id, checksum, outcome, applied_at, body)
        SELECT 3, 2, 'orphan', checksum, outcome, applied_at, body FROM dbo.__cohesion_changes WHERE run = 2
        """, "orphan")]
    public async Task BuildAsync_TamperedHistory_ShouldRefuseBeforeScripts(string tamper, string id)
    {
        // Arrange
        static void Current(SqlChangeLogBuilder log) => log.ChangeSet("probe").Sql("SELECT 2").RunOnChange();
        await using (var first = await ApplyAsync(log => log.ChangeSet("probe").Sql("SELECT 1").RunOnChange())) { }
        await using (var second = await ApplyAsync(Current)) { await ExecuteAsync(second, tamper); }
        var builder = Builder().AddDatabase("app", db => db
            .Script("before", "CREATE TABLE earlier (n INT)")
            .ChangeLog(Current));

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
        error.Message.ShouldContain(id);
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldNotContain("earlier");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should identify the malformed change log receipt")]
    [InlineData("cl1.invalid")]
    [InlineData("cl1.0.apply.users")]
    [InlineData("cl1.01.apply.users")]
    [InlineData("cl1.1.other.users")]
    [InlineData("cl1.1.apply.")]
    public async Task BuildAsync_MalformedReceipt_ShouldNameTheReceipt(string name)
    {
        // Arrange
        await using (var seed = await Builder().AddDatabase("app", db => db
            .Script(SqlChangeLogHistory.CreateTableScript, SqlChangeLogHistory.CreateTable)
            .Script(name, "SELECT 1")).BuildAsync()) { }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(CreateItems));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
        error.Message.ShouldContain(name, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse two interrupted change sets")]
    public async Task BuildAsync_TwoIncompleteReceipts_ShouldRefuse()
    {
        // Arrange
        await using (var seed = await ApplyAsync(CreateItems)) { }
        foreach (var name in new[] { "cl1.2.apply.one", "cl1.2.apply.two" })
        {
            await Should.ThrowAsync<DatabaseException>(async () => await Builder().AddDatabase("app",
                db => db.Script(name, "INSERT INTO missing VALUES (1)")).BuildAsync());
        }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(CreateItems));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should name the unmatched change when the log table and receipt disagree")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuildAsync_UnexplainedHistory_ShouldIdentifyTheUnmatchedChange(bool receiptOnly)
    {
        // Arrange
        await using (var seed = await Builder().AddDatabase("app", db =>
        {
            if (receiptOnly) { db.Script("cl1.log", "SELECT 1").Script("cl1.1.apply.stray", "SELECT 2"); }
            else
            {
                db.Script(SqlChangeLogHistory.CreateTableScript, SqlChangeLogHistory.CreateTable)
                    .Script("row", SqlChangeLogHistory.Render(new SqlChangeStep(1, SqlChangeOutcome.Applied,
                        new SqlChangeSet("stray", null, null, "SELECT 1", null, false))).Sql);
            }
        }).BuildAsync()) { }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(CreateItems));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
        error.Message.ShouldContain("stray");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Render: Should keep the script name and SQL identical across cultures")]
    public void Render_SameStep_ShouldUseInvariantTextAndDatabaseValues()
    {
        // Arrange
        var change = new SqlChangeSet("a.b", null, null, "SELECT 1", null, false);
        var step = new SqlChangeStep(1234, SqlChangeOutcome.Applied, change);
        var original = CultureInfo.CurrentCulture;
        try
        {
            // Act
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-EG");
            var first = SqlChangeLogHistory.Render(step);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var second = SqlChangeLogHistory.Render(step);

            // Assert
            second.ShouldBe(first);
            first.Name.ShouldBe("cl1.1234.apply.a.b");
            first.Sql.ShouldBe("SELECT 1\n;\n" +
                "INSERT INTO dbo.__cohesion_changes (position, run, id, author, comment, checksum, outcome, applied_at, body, rollback_body)\n" +
                "SELECT COALESCE(MAX(position), 0) + 1, 1234, 'a.b', NULL, NULL, '" + SqlChangeChecksum.Compute("SELECT 1") +
                "', 'Applied', CURRENT_TIMESTAMP, 'SELECT 1', NULL\nFROM dbo.__cohesion_changes;\n");
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Parse: Should round trip only canonical numbered script names")]
    [InlineData("cl1.1.apply.a.b", true)]
    [InlineData("cl1.9.undo.32.a.b", true)]
    [InlineData("cl1.10.revert.2.3.a", true)]
    [InlineData("cl1.10.revert.2.", false)]
    [InlineData("cl1.9.undo.0.a", false)]
    [InlineData("cl1.9.undo.03.a", false)]
    [InlineData("cl1.9.undo.9223372036854775808.a", false)]
    [InlineData("cl1.9.revert.a", false)]
    [InlineData("cl1.9.revert.-1.a", false)]
    [InlineData("cl1.32.adopt.12", true)]
    [InlineData("cl1.32.adopt.0", false)]
    [InlineData("cl1.32.adopt.01", false)]
    [InlineData("cl1.32.adopt.2147483648", false)]
    [InlineData("cl1.01.check.a", false)]
    [InlineData("cl1.2.check.a", false)]
    [InlineData("cl1.2.check.0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("cl1.2.check.0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeG", false)]
    public void Parse_NumberedScript_ShouldRequireCanonicalName(string name, bool valid)
    {
        // Act and assert
        if (valid) { SqlChangeScriptName.Parse(name).Name.ShouldBe(name); }
        else
        {
            Should.Throw<SqlSchemaMigrationException>(() => SqlChangeScriptName.Parse(name))
                .Diagnostics[0].Code.ShouldBe("CS03201");
        }
    }
}
