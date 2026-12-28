using System.Linq;
using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlDefinedFunctionTests
{
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Scripts retain their own altered tables across schema declaration evolution")]
    public async Task BuildAsync_ScriptAltersOwnTable_ShouldSurviveTypedEvolution()
    {
        // Arrange
        const string sql = "CREATE TABLE script_rows (id INT); ALTER TABLE script_rows ADD COLUMN extra INT; INSERT INTO script_rows VALUES (1, 2)";
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var first = await TypedScriptBuilder(storage, sql: sql).BuildAsync(CancellationToken.None)) { }
        var builder = SqlDatabaseEngine.CreateBuilder("sql-script");
        builder.Options.StorageStrategy = storage.CaptureDurableImages();
        builder.AddDatabase("functions", database =>
        {
            database.Schema(schema => schema.Table("typed_rows", table =>
            {
                table.Column("Id").IntType().NotNull();
                table.Constraint("PK_typed_rows").PrimaryKey("Id");
                table.Column("Next").IntType();
            }));
            database.Script("001", sql);
        });

        // Act
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.OpenDatabaseAsync("functions", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Assert
        (await RowsAsync(session, "SELECT id, extra FROM script_rows")).ShouldBe([[1, 2]]);
        database.Catalog.TryGetTable("dbo", "typed_rows", out var typed).ShouldBeTrue();
        typed.FindColumn("Next").ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - A later Build may alter a table created by an earlier script")]
    public async Task BuildAsync_LaterScriptAltersOwnTable_ShouldResumeAcrossBuilds()
    {
        // Arrange
        const string create = "CREATE TABLE script_rows (id INT); INSERT INTO script_rows VALUES (1)";
        const string alter = "ALTER TABLE script_rows ADD COLUMN extra INT; UPDATE script_rows SET extra = 2";
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var first = await TypedScriptBuilder(storage, sql: create).BuildAsync(CancellationToken.None)) { }
        var secondStorage = storage.CaptureDurableImages();

        // Act: the new forward-only script runs after the typed table gains Next.
        await using (var second = await LaterBuilder(secondStorage).BuildAsync(CancellationToken.None)) { }
        await using var third = await LaterBuilder(secondStorage.CaptureDurableImages()).BuildAsync(CancellationToken.None);
        var database = await third.OpenDatabaseAsync("functions", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Assert
        (await RowsAsync(session, "SELECT id, extra FROM script_rows")).ShouldBe([[1, 2]]);
        database.Catalog.Scripts.Count(script => script.Name is "001" or "002").ShouldBe(2);
        database.Catalog.TryGetTable("dbo", "typed_rows", out var typed).ShouldBeTrue();
        typed.FindColumn("Next").ShouldNotBeNull();

        static SqlDatabaseEngineBuilder LaterBuilder(CrashCaptureSqlStorageStrategy strategy)
        {
            var builder = SqlDatabaseEngine.CreateBuilder("sql-script");
            builder.Options.StorageStrategy = strategy;
            builder.AddDatabase("functions", database =>
            {
                database.Schema(schema => schema.Table("typed_rows", table =>
                {
                    table.Column("Id").IntType().NotNull();
                    table.Constraint("PK_typed_rows").PrimaryKey("Id");
                    table.Column("Next").IntType();
                }));
                database.Script("001", create);
                database.Script("002", alter);
            });
            return builder;
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Scripts may index and write typed tables across Builds")]
    public async Task BuildAsync_ScriptIndexesTypedTable_ShouldPreserveTypedSnapshot()
    {
        // Arrange
        const string sql = "CREATE INDEX script_ix ON typed_rows(Id); INSERT INTO typed_rows VALUES (3)";
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var first = await TypedScriptBuilder(storage, sql: sql).BuildAsync(CancellationToken.None)) { }

        // Act
        await using var engine = await TypedScriptBuilder(storage.CaptureDurableImages(), sql: sql).BuildAsync(CancellationToken.None);
        var database = await engine.OpenDatabaseAsync("functions", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Assert
        (await RowsAsync(session, "SELECT Id FROM typed_rows")).ShouldBe([[3]]);
        database.Catalog.Scripts.Single(script => script.Name == "001").Objects.ShouldContain("I:\"dbo\".\"typed_rows\".\"script_ix\"");
    }
}
