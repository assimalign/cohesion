using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlFunctionPublicationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - A TABLE body and the view calling it protect their inputs across reopen")]
    public async Task OpenDatabaseAsync_TableFunctionView_ShouldPreserveDependenciesAndOutput()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        const string query = "SELECT * FROM recent ORDER BY pos";
        await using (var engine = SqlDatabaseEngine.Create("table-function-view", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await RefuseAsync(session, "CREATE FUNCTION lookup_rows(p INT) RETURNS SETOF INT LANGUAGE SQL " +
                "BEGIN ATOMIC SELECT k FROM readings; END", "CS01014");
            database.Catalog.Functions.ShouldBeEmpty();
            await ExecuteAsync(session, "CREATE TABLE readings(k INT, v TEXT, spare INT)");
            await ExecuteAsync(session, "INSERT INTO readings VALUES (1,'a',5),(2,'b',6)");
            await ExecuteAsync(session, "CREATE FUNCTION lookup_rows(p INT) RETURNS TABLE(num INT, label TEXT) " +
                "LANGUAGE SQL STABLE BEGIN ATOMIC SELECT k,v FROM readings WHERE k>=p ORDER BY k; END");
            await ExecuteAsync(session, "CREATE VIEW recent AS SELECT * FROM lookup_rows(1) WITH ORDINALITY r(i,s,pos)");
            await ExecuteAsync(session, "ALTER TABLE readings DROP COLUMN spare");
            (await RowsAsync(session, query)).ShouldBe([[1, "a", 1L], [2, "b", 2L]]);
        }

        // Act
        await using var reopened = SqlDatabaseEngine.Create("table-function-view", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
        (await RowsAsync(reader, query)).ShouldBe([[1, "a", 1L], [2, "b", 2L]]);
        ulong generation = restored.Catalog.DdlGeneration;
        await RefuseAsync(reader, "DROP TABLE readings", "CS03302", "lookup_rows");
        await RefuseAsync(reader, "ALTER TABLE readings ALTER COLUMN k TYPE BIGINT", "CS03302", "lookup_rows");
        await RefuseAsync(reader, "ALTER TABLE readings DROP COLUMN v", "CS03302", "lookup_rows");
        await RefuseAsync(reader, "ALTER TABLE readings RENAME COLUMN k TO changed", "CS03302", "lookup_rows");
        await RefuseAsync(reader, "DROP FUNCTION lookup_rows(INT)", "CS03302", "recent");
        await RefuseAsync(reader, "CREATE OR REPLACE FUNCTION lookup_rows(p INT) RETURNS TABLE(num INT, changed TEXT) " +
            "LANGUAGE SQL STABLE BEGIN ATOMIC SELECT k,v FROM readings; END", "CS03304");
        await RefuseAsync(reader, "CREATE OR REPLACE FUNCTION lookup_rows(p INT) RETURNS SETOF INT " +
            "LANGUAGE SQL STABLE BEGIN ATOMIC SELECT k FROM readings; END", "CS03304");

        // Assert
        restored.Catalog.DdlGeneration.ShouldBe(generation);
        (await RowsAsync(reader, query)).ShouldBe([[1, "a", 1L], [2, "b", 2L]]);
        await ExecuteAsync(reader, "CREATE OR REPLACE FUNCTION lookup_rows(p INT) RETURNS TABLE(num INT, label TEXT) " +
            "LANGUAGE SQL STABLE BEGIN ATOMIC SELECT k,UPPER(v) FROM readings WHERE k>p; END");
        (await RowsAsync(reader, query)).ShouldBe([[2, "B", 1L]]);
        await ExecuteAsync(reader, "DROP VIEW recent");
        await ExecuteAsync(reader, "DROP FUNCTION lookup_rows(INT)");
        await ExecuteAsync(reader, "DROP TABLE readings");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Views over literal rows and dependent series rebind after reopen")]
    public async Task OpenDatabaseAsync_ValuesAndSeriesViews_ShouldKeepNamesAndTypes()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("source-views", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, "CREATE VIEW steps AS SELECT * FROM (VALUES (1,0.5,NULL),(2,1,NULL))");
            await ExecuteAsync(session, "CREATE VIEW expanded AS SELECT column1,s.* FROM steps " +
                "LEFT JOIN generate_series(1,column1) WITH ORDINALITY s(n,pos) ON TRUE");
        }

        // Act
        await using var reopened = SqlDatabaseEngine.Create("source-views", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
        var steps = restored.Catalog.Views.Single(view => view.Name == "steps");
        var rows = await RowsAsync(reader, "SELECT * FROM expanded ORDER BY column1,pos");

        // Assert
        steps.TableDependencies.ShouldBeEmpty();
        steps.Dependencies.ShouldBeEmpty();
        steps.FunctionCalls.ShouldBeEmpty();
        (await RowsAsync(reader, "SELECT * FROM steps ORDER BY column1")).ShouldBe([[1, 0.5m, null], [2, 1m, null]]);
        rows.ShouldBe([[1, 1, 1L], [2, 1, 1L], [2, 2, 2L]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A set-returning call in a scalar position receives a diagnostic")]
    [InlineData("SELECT readings(1)")]
    [InlineData("SELECT generate_series(1,3)")]
    [InlineData("SELECT 1 WHERE generate_series(1,3) > 1")]
    [InlineData("SELECT 1 WHERE readings(1) = 1")]
    [InlineData("SELECT COALESCE(readings(1),0)")]
    [InlineData("SELECT * FROM (VALUES (readings(1))) v")]
    [InlineData("SELECT * FROM generate_series(1,readings(2))")]
    public async Task ExecuteAsync_SetReturningCallOutsideFrom_ShouldRefuse(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("set-call", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE FUNCTION readings(p INT) RETURNS SETOF INT LANGUAGE SQL BEGIN ATOMIC SELECT p; END");

        // Act
        await RefuseAsync(session, sql, "CS01094");

        // Assert
        (await RowsAsync(session, "SELECT * FROM readings(1)")).ShouldBe([[1]]);
    }
}
