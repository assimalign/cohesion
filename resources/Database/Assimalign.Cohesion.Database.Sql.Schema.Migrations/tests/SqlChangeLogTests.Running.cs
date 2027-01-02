using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    private const string recordedIds = "SELECT id FROM dbo.__cohesion_changes ORDER BY position";
    private const string recordedRuns = "SELECT run FROM dbo.__cohesion_changes ORDER BY position";
    private const string allRows = "SELECT * FROM dbo.__cohesion_changes ORDER BY position";
    private const string viewColumns = "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'V' ORDER BY ORDINAL_POSITION";

    private static void DeclareRelease(SqlChangeLogBuilder log, int release)
    {
        log.ChangeSet("a").Sql("CREATE TABLE T (Id INT NOT NULL, A INT)");
        log.ChangeSet("v").RunOnChange().Sql(release < 3
            ? "CREATE OR REPLACE VIEW V AS SELECT Id FROM T"
            : "CREATE OR REPLACE VIEW V AS SELECT Id, A FROM T");
        if (release >= 2) { log.ChangeSet("c").Sql("ALTER TABLE T ADD COLUMN C INT"); }
        if (release >= 3) { log.ChangeSet("d").Sql("ALTER TABLE T ADD COLUMN D INT"); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should record the SQL and metadata of both change sets once")]
    public async Task BuildAsync_TwoChangeSets_ShouldRecordBothOnce()
    {
        // Arrange
        const string create = "CREATE TABLE items (Label TEXT)";
        const string insert = "INSERT INTO items VALUES ('O''Brien; Jr.') -- last line";
        const string rollback = "DELETE FROM items WHERE Label = 'O''Brien; Jr.';";
        static void Declare(SqlChangeLogBuilder log)
        {
            log.ChangeSet("items").Sql(create);
            log.ChangeSet("seed.v1's").Author("O'Brien").Comment("It's a test.").Sql(insert).Rollback(rollback);
        }

        // Act
        await using (var first = await ApplyAsync(Declare))
        { (await ValuesAsync(first, recordedIds)).ShouldBe(["items", "seed.v1's"]); }
        await using var engine = await ApplyAsync(Declare);

        // Assert
        (await ValuesAsync(engine, "SELECT Label FROM items")).ShouldBe(["O'Brien; Jr."]);
        (await ValuesAsync(engine, "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS " +
            "WHERE TABLE_NAME = '__cohesion_changes' ORDER BY ORDINAL_POSITION")).ShouldBe(
            ["position", "run", "id", "author", "comment", "checksum", "outcome", "applied_at", "schema_digest", "body", "rollback_body"]);
        const string history = " FROM dbo.__cohesion_changes ORDER BY position";
        (await ValuesAsync(engine, "SELECT position" + history)).ShouldBe([1L, 2L]);
        (await ValuesAsync(engine, recordedRuns)).ShouldBe([1L, 1L]);
        (await ValuesAsync(engine, "SELECT author" + history)).ShouldBe([null, "O'Brien"]);
        (await ValuesAsync(engine, "SELECT comment" + history)).ShouldBe([null, "It's a test."]);
        (await ValuesAsync(engine, "SELECT checksum" + history)).ShouldBe([SqlChangeChecksum.Compute(create), SqlChangeChecksum.Compute(insert)]);
        (await ValuesAsync(engine, "SELECT outcome" + history)).ShouldBe(["Applied", "Applied"]);
        (await ValuesAsync(engine, "SELECT applied_at" + history)).ShouldAllBe(value => value is DateTimeOffset);
        (await ValuesAsync(engine, "SELECT schema_digest" + history)).ShouldBe([null, null]);
        (await ValuesAsync(engine, "SELECT body" + history)).ShouldBe([create, insert]);
        (await ValuesAsync(engine, "SELECT rollback_body" + history)).ShouldBe([null, rollback]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should apply middle and final additions in order in the same run")]
    public async Task BuildAsync_MiddleAndEnd_ShouldRunOnlyNewChangesInOrder()
    {
        // Arrange
        const string create = "CREATE TABLE items (Id INT PRIMARY KEY)";
        const string seed = "INSERT INTO items VALUES (2)";
        await using (var first = await ApplyAsync(log =>
        {
            log.ChangeSet("items").Sql(create);
            log.ChangeSet("seed").Sql(seed);
        })) { }

        // Act
        await using var engine = await ApplyAsync(log =>
        {
            log.AllowRollback();
            log.ChangeSet("items").Sql(create);
            log.ChangeSet("middle").Sql("INSERT INTO items VALUES (1)");
            log.ChangeSet("seed").Sql(seed);
            log.ChangeSet("end").Sql("INSERT INTO items VALUES (3)");
        });

        // Assert
        (await ValuesAsync(engine, "SELECT Id FROM items ORDER BY Id")).ShouldBe([1, 2, 3]);
        (await ValuesAsync(engine, recordedIds)).ShouldBe(["items", "seed", "middle", "end"]);
        (await ValuesAsync(engine, recordedRuns)).ShouldBe([1L, 1L, 2L, 2L]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should preserve rows when a SQL file moves data and drops columns")]
    public async Task BuildAsync_MultiStatementFile_ShouldKeepTheRows()
    {
        // Arrange
        static void People(SqlChangeLogBuilder log) => log.ChangeSet("people")
            .Sql("CREATE TABLE people (Id INT PRIMARY KEY, GivenName TEXT, FamilyName TEXT)");
        await using (var first = await ApplyAsync(People))
        { await ExecuteAsync(first, "INSERT INTO people VALUES (1, 'Ada', 'Lovelace'), (2, 'Grace', 'Hopper')"); }
        using var file = new StreamReader(typeof(SqlChangeLogTests).Assembly.GetManifestResourceStream(
            typeof(SqlChangeLogTests), "TestObjects.FullName.csql")!);
        string sql = await file.ReadToEndAsync();

        // Act
        await using var engine = await ApplyAsync(log =>
        {
            People(log);
            log.ChangeSet("full-name").Sql(sql);
        });

        // Assert
        (await ValuesAsync(engine, "SELECT FullName FROM people ORDER BY Id")).ShouldBe(["Ada Lovelace", "Grace Hopper"]);
        (await ValuesAsync(engine, "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS " +
            "WHERE TABLE_NAME = 'people' ORDER BY ORDINAL_POSITION")).ShouldBe(["Id", "FullName"]);
        (await ValuesAsync(engine, "SELECT body FROM dbo.__cohesion_changes WHERE id = 'full-name'")).ShouldBe([sql]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should preserve a million characters of SQL across a restart")]
    public async Task BuildAsync_MillionCharacterBody_ShouldRoundTrip()
    {
        // Arrange
        const string start = "CREATE TABLE items (Id INT); -- ";
        string sql = start.PadRight(1_000_000, 'x');

        // Act
        await using (var first = await ApplyAsync(log => log.ChangeSet("items").Sql(sql))) { }
        await using var engine = await Builder().BuildAsync();

        // Assert
        (await ValuesAsync(engine, "SELECT body FROM dbo.__cohesion_changes")).ShouldBe([sql]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should ignore formatting, metadata and ID case after completion")]
    public async Task BuildAsync_ReformattedSql_ShouldKeepTheOriginalRecord()
    {
        // Arrange
        const string original = "CREATE TABLE items (Id INT);";
        await using (var first = await ApplyAsync(log => log.ChangeSet("items").Sql(original))) { }

        // Act
        await using var engine = await ApplyAsync(log => log.ChangeSet("ITEMS").Author("Ada").Comment("New note")
            .Sql("-- a table\n CREATE  TABLE /* note */ items\n  (Id INT)").Rollback("DROP TABLE items"));

        // Assert
        (await ValuesAsync(engine, recordedIds)).ShouldBe(["items"]);
        (await ValuesAsync(engine, "SELECT body FROM dbo.__cohesion_changes")).ShouldBe([original]);
        (await ValuesAsync(engine, "SELECT author FROM dbo.__cohesion_changes")).ShouldBe([null]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should replace the view and append a row only when its SQL changes")]
    public async Task BuildAsync_RunOnChange_ShouldReplaceTheViewOnce()
    {
        // Arrange
        static void Declare(SqlChangeLogBuilder log, int id)
        {
            log.ChangeSet("items").Sql("CREATE TABLE items (Id INT); INSERT INTO items VALUES (1), (2);");
            log.ChangeSet("visible").RunOnChange().Sql($"CREATE OR REPLACE VIEW visible_items AS SELECT Id FROM items WHERE Id = {id}");
        }
        await using (var first = await ApplyAsync(log => Declare(log, 1)))
        { (await ValuesAsync(first, "SELECT Id FROM visible_items")).ShouldBe([1]); }

        // Act
        await using (var changed = await ApplyAsync(log => Declare(log, 2))) { }
        await using var engine = await ApplyAsync(log => Declare(log, 2));

        // Assert
        (await ValuesAsync(engine, "SELECT Id FROM visible_items")).ShouldBe([2]);
        (await ValuesAsync(engine, recordedIds)).ShouldBe(["items", "visible", "visible"]);
        (await ValuesAsync(engine, recordedRuns)).ShouldBe([1L, 1L, 2L]);
        (await ValuesAsync(engine, "SELECT outcome FROM dbo.__cohesion_changes ORDER BY position"))
            .ShouldBe(["Applied", "Applied", "Reapplied"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should keep the newer view and all history on older starts")]
    [InlineData(SqlProvisioningMode.Apply, 2, 2, 3, 1, 1, 3)]
    [InlineData(SqlProvisioningMode.Verify, 2)]
    [InlineData(SqlProvisioningMode.Verify, 1)]
    public async Task BuildAsync_OlderRelease_ShouldKeepTheNewerView(SqlProvisioningMode mode, params int[] releases)
    {
        // Arrange
        await using (var first = await ApplyAsync(log => DeclareRelease(log, 1))) { }
        await using (var second = await ApplyAsync(log => DeclareRelease(log, 2))) { }
        List<object?> history;
        await using (var third = await ApplyAsync(log => DeclareRelease(log, 3)))
        {
            (await ValuesAsync(third, recordedIds)).ShouldBe(["a", "v", "c", "v", "d"]);
            (await ValuesAsync(third, recordedRuns)).ShouldBe([1L, 1L, 2L, 3L, 3L]);
            (await ValuesAsync(third, viewColumns)).ShouldBe(["Id", "A"]);
            history = await ValuesAsync(third, allRows);
        }

        // Act and assert
        foreach (int release in releases)
        {
            await using var engine = await ApplyAsync(log => DeclareRelease(log, release), mode);
            (await ValuesAsync(engine, allRows)).ShouldBe(history);
            (await ValuesAsync(engine, viewColumns)).ShouldBe(["Id", "A"]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should start older releases that add no changes")]
    public async Task BuildAsync_OlderReleasesWithoutAdditions_ShouldKeepTheInitialRelease()
    {
        // Arrange
        List<object?> history;
        await using (var third = await ApplyAsync(log => DeclareRelease(log, 3)))
        { history = await ValuesAsync(third, allRows); }

        // Act and assert
        foreach (int release in new[] { 2, 1 })
        {
            await using var engine = await ApplyAsync(log => DeclareRelease(log, release));
            (await ValuesAsync(engine, allRows)).ShouldBe(history);
            (await ValuesAsync(engine, viewColumns)).ShouldBe(["Id", "A"]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should rerun each release's view when only its text changed")]
    public async Task BuildAsync_OnlyViewChanged_ShouldRunBothVersionsAgain()
    {
        // Arrange
        const string original = "DROP VIEW IF EXISTS V; CREATE VIEW V AS SELECT Id FROM T";
        const string edited = "DROP VIEW IF EXISTS V; CREATE VIEW V AS SELECT Id, A FROM T";
        static void Declare(SqlChangeLogBuilder log, string view)
        {
            log.ChangeSet("a").Sql("CREATE TABLE T (Id INT NOT NULL, A INT)");
            log.ChangeSet("v").RunOnChange().Sql(view);
            log.ChangeSet("c").Sql("ALTER TABLE T ADD COLUMN C INT");
        }
        await using (var second = await ApplyAsync(log => Declare(log, original))) { }
        await using (var third = await ApplyAsync(log => Declare(log, edited)))
        { (await ValuesAsync(third, viewColumns)).ShouldBe(["Id", "A"]); }

        // Act
        await using (var older = await ApplyAsync(log => Declare(log, original)))
        { (await ValuesAsync(older, viewColumns)).ShouldBe(["Id"]); }
        await using var newer = await ApplyAsync(log => Declare(log, edited));

        // Assert
        (await ValuesAsync(newer, viewColumns)).ShouldBe(["Id", "A"]);
        (await ValuesAsync(newer, recordedIds)).ShouldBe(["a", "v", "c", "v", "v", "v"]);
        (await ValuesAsync(newer, "SELECT body FROM dbo.__cohesion_changes WHERE id = 'v' ORDER BY position"))
            .ShouldBe([original, edited, original, edited]);
    }
}
