using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    private static SqlSchema ItemsAtRevision(int revision) => SqlSchema.Create("app", db => db.Schema(s =>
        s.Table("items", table =>
        {
            table.Column("Id").IntType().NotNull();
            if (revision >= 2) { table.Column("Note").TextType(); }
            if (revision >= 3) { table.Column("Qty").IntType(); }
        })));

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Record each automatic plan once with its SQL and digest")]
    public async Task BuildAsync_TwoAutomaticRevisions_ShouldRecordTheExecutedPlans()
    {
        // Arrange
        var first = ItemsAtRevision(1);
        var next = ItemsAtRevision(2);
        const string create = "CREATE TABLE dbo.items (Id INT NOT NULL);\n";
        const string alter = "ALTER TABLE dbo.items ADD COLUMN Note TEXT NULL;\n";

        // Act
        await using (var initial = await ApplyAsync(first)) { }
        await using (var changed = await ApplyAsync(next)) { }
        await using (var repeated = await ApplyAsync(next)) { }
        await using var engine = await ApplyAsync(next, SqlProvisioningMode.Verify);

        // Assert
        const string history = " FROM dbo.__cohesion_changes ORDER BY position";
        (await ValuesAsync(engine, "SELECT position" + history)).ShouldBe([1L, 2L]);
        (await ValuesAsync(engine, "SELECT run" + history)).ShouldBe([1L, 2L]);
        (await ValuesAsync(engine, "SELECT id" + history)).ShouldBe(["schema:1", "schema:2"]);
        (await ValuesAsync(engine, "SELECT outcome" + history)).ShouldBe(["Migrated", "Migrated"]);
        (await ValuesAsync(engine, "SELECT body" + history)).ShouldBe([create, alter]);
        (await ValuesAsync(engine, "SELECT checksum" + history)).ShouldBe([SqlChangeChecksum.Compute(create), SqlChangeChecksum.Compute(alter)]);
        (await ValuesAsync(engine, "SELECT schema_digest" + history)).ShouldBe([first.Compile().Hash, next.Compile().Hash]);
        (await ValuesAsync(engine, "SELECT applied_at" + history)).ShouldAllBe(value => value is DateTimeOffset);
        (await ValuesAsync(engine, "SELECT rollback_body" + history)).ShouldBe([null, null]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Use only the highest run and position of earlier automatic changes")]
    public async Task BuildAsync_MissingAutomaticChange_ShouldStillPlanFromTheDocument()
    {
        // Arrange
        await using (var first = await ApplyAsync(ItemsAtRevision(1))) { }
        await using (var second = await ApplyAsync(ItemsAtRevision(2)))
        {
            await ExecuteAsync(second, "DELETE FROM dbo.__cohesion_changes WHERE run = 2");
            await ExecuteAsync(second, "UPDATE dbo.__cohesion_changes SET run = 8, schema_digest = 'wrong'");
        }

        // Act
        await using var upgraded = await ApplyAsync(ItemsAtRevision(3));

        // Assert
        (await ValuesAsync(upgraded, columns)).ShouldBe(["Id", "Note", "Qty"]);
        (await ValuesAsync(upgraded, "SELECT id FROM dbo.__cohesion_changes ORDER BY position")).ShouldBe(["schema:1", "schema:3"]);
        (await ValuesAsync(upgraded, "SELECT run FROM dbo.__cohesion_changes ORDER BY position")).ShouldBe([8L, 9L]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Resume on either side of the automatic change row")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_InterruptedHistoryInsert_ShouldRecordTheChangeAndDocumentOnce(bool afterChange)
    {
        // Arrange
        var first = ItemsAtRevision(1);
        var next = ItemsAtRevision(2);
        await using (var initial = await ApplyAsync(first)) { }
        string table = afterChange ? "dbo.__cohesion_schema" : "dbo.__cohesion_changes";
        string column = afterChange ? "revision" : "run";
        await using (var blocked = await Builder().AddDatabase("app", db => db.Script("block",
            $"ALTER TABLE {table} ADD CONSTRAINT block_insert CHECK ({column} < 2)")).BuildAsync(CancellationToken.None)) { }

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(() => ApplyAsync(next));
        failure.InnerException.ShouldBeOfType<SqlConstraintViolationException>().ConstraintName.ShouldBe("block_insert");
        const string ids = "SELECT id FROM dbo.__cohesion_changes ORDER BY position";
        await using (var repair = await Builder().AddDatabase("app", db => db.Script("repair",
            $"ALTER TABLE {table} DROP CONSTRAINT block_insert")).BuildAsync(CancellationToken.None))
        {
            (await ValuesAsync(repair, columns)).ShouldBe(["Id", "Note"]);
            (await ValuesAsync(repair, revisions)).ShouldBe([first.Compile().Hash]);
            (await ValuesAsync(repair, ids)).ShouldBe(afterChange ? ["schema:1", "schema:2"] : ["schema:1"]);
        }
        await using var resumed = await ApplyAsync(next);

        // Assert
        (await ValuesAsync(resumed, revisions)).ShouldBe([first.Compile().Hash, next.Compile().Hash]);
        (await ValuesAsync(resumed, ids)).ShouldBe(["schema:1", "schema:2"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Start recording changes on the first new plan after older revisions")]
    public async Task BuildAsync_OlderRevisionsWithoutRows_ShouldKeepRevisionAndStartFirstRun()
    {
        // Arrange a database with two automatic receipts and documents, before the shared change table.
        var first = ItemsAtRevision(1).Compile();
        var second = ItemsAtRevision(2);
        var next = second.Compile();
        await using (var seed = await Builder().AddDatabase("app", db => db
            .Script(new SqlSchemaTransition(0, null, first.Hash).Name,
                "CREATE TABLE dbo.__cohesion_schema (revision BIGINT NOT NULL, part INT NOT NULL, " +
                "parts INT NOT NULL, digest VARCHAR(64) NOT NULL, payload TEXT NOT NULL, PRIMARY KEY (revision, part));\n" +
                "CREATE TABLE dbo.items (Id INT NOT NULL);\n" + SqlSchemaHistory.Insert(first))
            .Script(new SqlSchemaTransition(1, first.Hash, next.Hash).Name,
                "ALTER TABLE dbo.items ADD COLUMN Note TEXT NULL;\n" + SqlSchemaHistory.Insert(next)))
            .BuildAsync(CancellationToken.None)) { }

        // Act
        await using (var unchanged = await ApplyAsync(second))
        { (await ValuesAsync(unchanged, tables)).ShouldNotContain("__cohesion_changes"); }
        var third = ItemsAtRevision(3);
        await using var upgraded = await ApplyAsync(third);

        // Assert
        (await ValuesAsync(upgraded, revisions)).ShouldBe([first.Hash, next.Hash, third.Compile().Hash]);
        (await ValuesAsync(upgraded, "SELECT id FROM dbo.__cohesion_changes")).ShouldBe(["schema:3"]);
        (await ValuesAsync(upgraded, "SELECT run FROM dbo.__cohesion_changes")).ShouldBe([1L]);
    }
}
