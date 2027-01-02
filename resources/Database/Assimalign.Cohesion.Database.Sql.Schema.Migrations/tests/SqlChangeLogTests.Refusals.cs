using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should name the edited change set and leave the database untouched")]
    public async Task BuildAsync_ChangedSql_ShouldNameTheChangeAndLeaveTheDatabaseAlone()
    {
        // Arrange
        const string create = "CREATE TABLE items (Id INT)";
        await using (var first = await ApplyAsync(log => log.ChangeSet("inventory").Sql(create)))
        { await ExecuteAsync(first, "INSERT INTO items VALUES (42)"); }

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
        {
            log.ChangeSet("before").Sql("CREATE TABLE earlier (Id INT)");
            log.ChangeSet("inventory").Sql("CREATE TABLE items (Id BIGINT)");
        }));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03201");
        failure.Message.ShouldContain("changelog");
        failure.Message.ShouldContain("'app'");
        failure.Message.ShouldContain("inventory");
        failure.Message.ShouldContain("add a new change set, or mark it RunOnChange");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldNotContain("earlier");
        (await ValuesAsync(reopened, "SELECT Id FROM items")).ShouldBe([42]);
        (await ValuesAsync(reopened, "SELECT body FROM dbo.__cohesion_changes")).ShouldBe([create]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should leave newer changes in place and refuse missing earlier changes")]
    public async Task BuildAsync_UndeclaredChange_ShouldLeaveOnlyNewerChangesAlone()
    {
        // Arrange
        const string first = "CREATE TABLE items (Id INT)";
        const string second = "CREATE TABLE extras (Id INT)";
        await using (var seed = await ApplyAsync(log =>
        {
            log.ChangeSet("items").Sql(first);
            log.ChangeSet("extras").Sql(second);
        })) { }

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(() =>
            ApplyAsync(log => log.ChangeSet("extras").Sql(second)));
        await using var older = await ApplyAsync(log => log.ChangeSet("items").Sql(first));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03201");
        failure.Message.ShouldBe("SQL engine 'changelog', database 'app', change log. " +
            "Change set 'items' ran on this database, but this log does not have it, and change set 'extras' comes after it. " +
            "Restore 'items' to the log before 'extras'.");
        (await ValuesAsync(older, recordedIds)).ShouldBe(["items", "extras"]);
        (await ValuesAsync(older, tables)).ShouldContain("extras");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse an older release's hotfix before any change")]
    [InlineData(SqlProvisioningMode.Apply, false)]
    [InlineData(SqlProvisioningMode.Verify, false)]
    [InlineData(SqlProvisioningMode.Apply, true)]
    public async Task BuildAsync_OlderHotfix_ShouldLeaveHistoryAndTablesAlone(SqlProvisioningMode mode, bool rollback)
    {
        // Arrange
        List<object?> history, names;
        await using (var third = await ApplyAsync(log => DeclareRelease(log, 3)))
        {
            history = await ValuesAsync(third, allRows);
            names = await ValuesAsync(third, tables);
        }

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
        {
            await using var engine = await ApplyAsync(log =>
            {
                DeclareRelease(log, 2);
                log.ChangeSet("h").Sql("CREATE TABLE H (Id INT)");
                if (rollback) { log.AllowRollback(); }
            }, mode);
        });

        // Assert
        failure.Diagnostics[0].Code.ShouldBe(rollback ? "CS03105" : "CS03201");
        failure.Message.ShouldBe("SQL engine 'changelog', database 'app', change log. " + (rollback
            ? "Rollback of change set 'd' is not built yet. Omit AllowRollback to leave newer changes in place."
            : "Change set 'd' ran on this database, but this log does not have it, and change set 'h' comes after it. " +
                "Restore 'd' to the log before 'h'."));
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, allRows)).ShouldBe(history);
        (await ValuesAsync(reopened, tables)).ShouldBe(names);
        (await ValuesAsync(reopened, viewColumns)).ShouldBe(["Id", "A"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse empty SQL or a swallowed history INSERT before any change")]
    [InlineData("CREATE TABLE later (Id INT); /* open")]
    [InlineData("INSERT INTO earlier VALUES ('open")]
    [InlineData("-- no statement\n/* just a comment */")]
    public async Task BuildAsync_InvalidScriptBoundary_ShouldRefuseBeforeCreatingHistory(string sql)
    {
        // Arrange
        var builder = Builder().AddDatabase("app", db => db.ChangeLog(log =>
        {
            log.ChangeSet("before").Sql("CREATE TABLE earlier (Label TEXT)");
            log.ChangeSet("unfinished").Sql(sql);
        }));

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

        // Assert
        failure.Message.ShouldContain("unfinished");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should name all pending changes in Verify without rehearsing or applying them")]
    public async Task BuildAsync_Verify_ShouldAcceptOnlyTheCurrentLog()
    {
        // Arrange
        static void Current(SqlChangeLogBuilder log) => log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)");
        await using (var seed = await ApplyAsync(Current)) { }

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
        {
            Current(log);
            log.ChangeSet("more").Sql("CREATE TABLE extras (Id INT)");
            log.ChangeSet("broken").Sql("INSERT INTO missing VALUES (1)");
        }, SqlProvisioningMode.Verify));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03103");
        failure.Message.ShouldContain("more");
        failure.Message.ShouldContain("broken");
        await using var verified = await ApplyAsync(Current, SqlProvisioningMode.Verify);
        (await ValuesAsync(verified, recordedIds)).ShouldBe(["items"]);
        (await ValuesAsync(verified, tables)).ShouldNotContain("extras");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - ChangeLog: Should refuse combining Schema and ChangeLog in either order")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void ChangeLog_WithSchema_ShouldRefuseTheSecondCall(bool logFirst, bool compiled)
    {
        // Arrange
        var schema = SqlSchema.Create("app", _ => { });
        Builder().AddDatabase("app", db =>
        {
            void DeclareSchema()
            {
                if (compiled) { db.Schema(schema); }
                else { db.Schema(_ => { }); }
            }
            void DeclareLog() => db.ChangeLog(log => log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)"));
            if (logFirst) { DeclareLog(); }
            else { DeclareSchema(); }

            // Act
            var failure = Should.Throw<InvalidOperationException>(logFirst ? DeclareSchema : DeclareLog);

            // Assert
            failure.Message.ShouldContain("schema check");
            failure.Message.ShouldContain("not built yet");
        });
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse takeover of a matching table or schema history")]
    [InlineData("ITEMS")]
    [InlineData("__cohesion_schema")]
    public async Task BuildAsync_TablePredatesLog_ShouldRefuseBeforeAnyScript(string table)
    {
        // Arrange
        await using (var seed = await Builder().AddDatabase("app").BuildAsync())
        { await ExecuteAsync(seed, $"CREATE TABLE dbo.{table} (Id INT)"); }
        var builder = Builder().AddDatabase("app", db =>
        {
            db.Script("before", "CREATE TABLE earlier (Id INT)");
            db.ChangeLog(log => log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)"));
        });

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

        // Assert
        failure.Message.ShouldContain("taking over an existing database");
        failure.Message.ShouldContain("not built yet");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldBe([table]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse rollback even when the recorded change has rollback SQL")]
    public async Task BuildAsync_RollbackRequested_ShouldRefuseBeforeAnyChange()
    {
        // Arrange
        const string first = "CREATE TABLE items (Id INT)";
        await using (var seed = await ApplyAsync(log =>
        {
            log.ChangeSet("items").Sql(first);
            log.ChangeSet("extras").Sql("CREATE TABLE extras (Id INT)").Rollback("DROP TABLE extras");
        })) { }

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
        {
            log.AllowRollback();
            log.ChangeSet("items").Sql(first);
            log.ChangeSet("more").Sql("CREATE TABLE more (Id INT)");
        }));

        // Assert
        failure.Message.ShouldContain("rollback");
        failure.Message.ShouldContain("not built yet");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, recordedIds)).ShouldBe(["items", "extras"]);
        (await ValuesAsync(reopened, tables)).ShouldBe(["__cohesion_changes", "items", "extras"], ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse a change set that creates the log table")]
    public async Task BuildAsync_ReservedTable_ShouldRefuseBeforeBootstrap()
    {
        // Arrange
        var builder = Builder().AddDatabase("app", db => db.ChangeLog(log =>
            log.ChangeSet("conflict").Sql("CREATE TABLE dbo.__Cohesion_Changes (Id INT)")));

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

        // Assert
        error.Message.ShouldContain("__cohesion_changes");
        await CheckUntouchedAsync();
    }
}
