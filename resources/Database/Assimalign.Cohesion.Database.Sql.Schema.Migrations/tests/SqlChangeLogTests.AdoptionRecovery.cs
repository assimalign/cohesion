using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    private const string initialItems = "CREATE TABLE items (Id INT)";
    private const string initialExtras = "CREATE TABLE extras (Id INT)";
    private const string existingTables = initialItems + "; " + initialExtras + "; INSERT INTO items VALUES (10)";

    private static void DeclareAdoption(SqlChangeLogBuilder log)
    {
        log.ChangeSet("items").Sql(initialItems);
        log.ChangeSet("extras").Sql(initialExtras);
        log.ChangeSet("load").Sql("INSERT INTO items VALUES (20)");
        log.ChangeSet("more").Sql("INSERT INTO items VALUES (30)");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should restart an adopting build on either side of each script boundary")]
    [InlineData("cl1.log", false, 0, null)]
    [InlineData("cl1.log", true, 2, "cl1.1.adopt.2")]
    [InlineData("cl1.1.adopt.2", false, 2, null)]
    [InlineData("cl1.1.adopt.2", true, 2, "cl1.1.apply.load")]
    [InlineData("cl1.1.apply.load", false, 3, null)]
    [InlineData("cl1.1.apply.more", false, 4, null)]
    [InlineData("cl1.1.apply.more", true, 5, "cl1.1.check.")]
    public async Task BuildAsync_InterruptedAdoption_ShouldNeverRunAnAdoptedOrCommittedChange(
        string script, bool afterCommit, int saved, string? interrupted)
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app", db => db.Script("setup", existingTables)).BuildAsync()) { }
        var schema = SqlSchema.Create("app", db => db.Schema(s =>
        {
            s.Table("items", t => t.Column("Id").IntType());
            s.Table("extras", t => t.Column("Id").IntType());
        }));
        SqlDatabaseEngineBuilder Declare(SqlProvisioningMode mode) => Builder().AddDatabase("app", db =>
        {
            db.ChangeLog(DeclareAdoption).Schema(schema);
            db.Provisioning = mode;
        });
        using var cancellation = new CancellationTokenSource();
        using (new CancelAfterScript(script, cancellation, afterCommit))
        {
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await Declare(SqlProvisioningMode.Apply).BuildAsync(cancellation.Token));
        }
        cancellation.IsCancellationRequested.ShouldBeTrue();
        object?[] ids = ["items", "extras", "load", "more", "schema"];
        IReadOnlyList<SqlScriptReceipt> recorded = [];
        await using (var stopped = await Builder().AddDatabase("app", db => db.Scripts((_, receipts, _) =>
        {
            recorded = receipts;
            return new([]);
        })).BuildAsync())
        {
            recorded.Single(r => r.Name == script).IsComplete.ShouldBeTrue();
            var unfinished = recorded.Where(r => !r.IsComplete);
            if (interrupted is null) { unfinished.ShouldBeEmpty(); }
            else { unfinished.ShouldHaveSingleItem().Name.ShouldStartWith(interrupted); }
            (await ValuesAsync(stopped, recordedIds)).ShouldBe(ids.Take(saved));
            int inserted = saved >= 4 ? 2 : saved == 3 || interrupted == "cl1.1.apply.load" ? 1 : 0;
            (await ValuesAsync(stopped, itemIds)).ShouldBe(new object?[] { 10, 20, 30 }.Take(1 + inserted));
        }

        // Act
        await using (var resumed = await Declare(SqlProvisioningMode.Apply).BuildAsync()) { }
        await using var verified = await Declare(SqlProvisioningMode.Verify).BuildAsync();

        // Assert
        (await ValuesAsync(verified, itemIds)).ShouldBe([10, 20, 30]);
        (await ValuesAsync(verified, recordedIds)).ShouldBe(saved == 5 ? [.. ids, "schema"] : ids);
        (await ValuesAsync(verified, adoptionOutcomes)).ShouldBe(saved == 5
            ? ["Adopted", "Adopted", "Applied", "Applied", "Checked", "Checked"]
            : ["Adopted", "Adopted", "Applied", "Applied", "Checked"]);
        if (saved == 5)
        { (await ValuesAsync(verified, recordedRuns)).ShouldBe([1L, 1L, 1L, 1L, 1L, 2L]); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should retry adoption under the next run when its receipt has no rows")]
    public async Task BuildAsync_SecondAdoptedRowBlocked_ShouldLeaveNeitherRowAndDecideAgain()
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app", db => db.Script("setup", existingTables)
            .Script(SqlChangeLogHistory.CreateTableScript, SqlChangeLogHistory.CreateTable)
            .Script("block", "ALTER TABLE dbo.__cohesion_changes ADD CONSTRAINT block_second CHECK (id <> 'extras')"))
            .BuildAsync()) { }
        var failure = await Should.ThrowAsync<SqlScriptException>(() => ApplyAsync(DeclareAdoption));
        failure.Message.ShouldContain("Script 'cl1.1.adopt.2', statement 1 failed.", Case.Sensitive);
        await using (var stopped = await Builder().AddDatabase("app", db => db.Scripts((_, receipts, _) =>
        {
            receipts.Single(r => r.Name == "cl1.1.adopt.2").IsComplete.ShouldBeFalse();
            return new([]);
        })).BuildAsync())
        {
            (await ValuesAsync(stopped, recordedIds)).ShouldBeEmpty();
            (await ValuesAsync(stopped, itemIds)).ShouldBe([10]);
        }

        // Act
        await using (var resumed = await Builder().AddDatabase("app", db => db
            .Script("repair", "ALTER TABLE dbo.__cohesion_changes DROP CONSTRAINT block_second")
            .ChangeLog(DeclareAdoption)).BuildAsync()) { }
        await using var verified = await ApplyAsync(DeclareAdoption, SqlProvisioningMode.Verify);

        // Assert
        (await ValuesAsync(verified, itemIds)).ShouldBe([10, 20, 30]);
        (await ValuesAsync(verified, recordedRuns)).ShouldBe([2L, 2L, 2L, 2L]);
        (await ValuesAsync(verified, adoptionOutcomes)).ShouldBe(["Adopted", "Adopted", "Applied", "Applied"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should require exactly the adopted rows named in the receipt")]
    [InlineData("DELETE FROM dbo.__cohesion_changes WHERE id = 'extras'")]
    [InlineData("DELETE FROM dbo.__cohesion_changes WHERE outcome = 'Adopted'")]
    [InlineData("UPDATE dbo.__cohesion_changes SET run = 2 WHERE id = 'items'")]
    [InlineData("""
        INSERT INTO dbo.__cohesion_changes (position, run, id, checksum, outcome, applied_at, body)
        SELECT 5, 1, 'stray', checksum, outcome, applied_at, body FROM dbo.__cohesion_changes WHERE id = 'items'
        """)]
    public async Task BuildAsync_DamagedAdoption_ShouldRefuseTheHistory(string tamper)
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app", db => db.Script("setup", existingTables)).BuildAsync()) { }
        await using (var adopted = await ApplyAsync(DeclareAdoption)) { await ExecuteAsync(adopted, tamper); }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(DeclareAdoption));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse a schema alone after a log applies or adopts a change")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_SchemaAfterLog_ShouldRequireTheLogEvenWhenTheOldDocumentMatches(bool adopt)
    {
        // Arrange
        var schema = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t => t.Column("Id").IntType())));
        if (adopt)
        {
            await using var old = await Builder().AddDatabase(schema).BuildAsync();
        }
        await using (var logged = await ApplyAsync(log => log.ChangeSet("items").Sql(initialItems))) { }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
            await Builder().AddDatabase(schema).BuildAsync());

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03105");
        error.Message.ShouldContain("ChangeLog");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should require the old program to finish an interrupted automatic migration")]
    [InlineData(SqlProvisioningMode.Apply)]
    [InlineData(SqlProvisioningMode.Verify)]
    public async Task BuildAsync_InterruptedAutomaticChange_ShouldRefuseTheLog(SqlProvisioningMode mode)
    {
        // Arrange
        await using (var old = await Builder().AddDatabase("app", db => db
            .Schema(s => s.Table("items", t => t.Column("Id").IntType()))).BuildAsync())
        { await ExecuteAsync(old, "INSERT INTO items VALUES (-1)"); }
        var broken = Builder().AddDatabase("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType();
            t.Constraint("positive").Check("Id > 0");
        })));
        await Should.ThrowAsync<SqlScriptException>(async () => await broken.BuildAsync());

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() =>
            ApplyAsync(log => log.ChangeSet("items").Sql(initialItems), mode));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03202");
        error.Message.ShouldContain("program");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, adoptionOutcomes)).ShouldBe(["Migrated"]);
    }
}
