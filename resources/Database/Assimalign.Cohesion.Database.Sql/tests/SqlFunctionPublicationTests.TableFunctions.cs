using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlFunctionPublicationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - A replacement table body reaches its callers together at commit")]
    public async Task ExecuteAsync_TableFunctionReplacement_ShouldPublishBodyAndNotificationTogether()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fn-replace", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(writer, "CREATE FUNCTION expand_rows(p INT) RETURNS TABLE(n INT) LANGUAGE SQL STABLE BEGIN ATOMIC SELECT p; END");
        await ExecuteAsync(writer, "CREATE VIEW expanded AS SELECT n FROM expand_rows(1)");
        const string replace = "CREATE OR REPLACE FUNCTION expand_rows(p INT) RETURNS TABLE(n INT) LANGUAGE SQL STABLE BEGIN ATOMIC SELECT p + 1; END";
        const string query = "SELECT n FROM expanded";
        string signature = database.Catalog.Functions.ShouldHaveSingleItem().Signature;
        var changed = new List<string>();
        database.Catalog.FunctionInvalidated += changed.Add;

        // Act
        await ExecuteAsync(writer, "BEGIN");
        await ExecuteAsync(writer, replace);
        (await RowsAsync(writer, query)).ShouldBe([[2]]);
        (await RowsAsync(reader, query)).ShouldBe([[1]]);
        await ExecuteAsync(writer, "ROLLBACK");
        changed.ShouldBeEmpty();
        (await RowsAsync(writer, query)).ShouldBe([[1]]);
        await ExecuteAsync(writer, "BEGIN");
        await ExecuteAsync(writer, replace);
        await ExecuteAsync(writer, "COMMIT");

        // Assert
        await RefuseAsync(writer, "CREATE OR REPLACE FUNCTION expand_rows(p INT) RETURNS TABLE(n INT) " +
            "LANGUAGE SQL STABLE BEGIN ATOMIC SELECT 'incompatible'; END", "CS03301");
        changed.ShouldBe([signature]);
        (await RowsAsync(reader, query)).ShouldBe([[2]]);
        (await RowsAsync(reader, "SELECT FUNCTION_KIND, RETURN_TYPE FROM COHESION_SCHEMA.FUNCTIONS " +
            "WHERE FUNCTION_NAME = 'expand_rows'")).ShouldBe([["TABLE", "TABLE(\"n\" INTEGER)"]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A TABLE output domain is checked on each emitted row and protects its declaration")]
    public async Task ExecuteAsync_DomainInSecondOutput_ShouldEnforceAndTrackTheDomain()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fn-output-domain", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE DOMAIN positive_id AS INT NOT NULL CHECK(VALUE > 0)");
        await ExecuteAsync(session, "CREATE FUNCTION guarded_rows(p INT) RETURNS TABLE(n BIGINT, checked_id positive_id) " +
            "LANGUAGE SQL IMMUTABLE STRICT BEGIN ATOMIC SELECT p,p; END");

        // Act
        (await RowsAsync(session, "SELECT * FROM guarded_rows(4)")).ShouldBe([[4L, 4]]);
        (await RowsAsync(session, "SELECT * FROM guarded_rows(NULL)")).ShouldBeEmpty();
        var failure = await SqlConstraintAssertions.ThrowAsync(() => RowsAsync(session, "SELECT * FROM guarded_rows(-1)"));

        // Assert
        failure.ConstraintKind.ShouldBe("DOMAIN");
        await RefuseAsync(session, "DROP DOMAIN positive_id", "CS03302", "guarded_rows");
        await ExecuteAsync(session, "DROP FUNCTION guarded_rows(INT)");
        await ExecuteAsync(session, "CREATE FUNCTION guarded_input(p positive_id) RETURNS SETOF INT " +
            "LANGUAGE SQL STRICT BEGIN ATOMIC SELECT p; END");
        await SqlConstraintAssertions.ThrowAsync(() => RowsAsync(session, "SELECT * FROM guarded_input(NULL)"));
        await ExecuteAsync(session, "DROP FUNCTION guarded_input(positive_id)");
        await ExecuteAsync(session, "DROP DOMAIN positive_id");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Nested table functions and views reopen with their original overload and delimited outputs")]
    public async Task OpenDatabaseAsync_MoreSpecificTableOverload_ShouldKeepPinnedCalls()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("fn-overload", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, """
                CREATE FUNCTION choose_row(x BIGINT) RETURNS TABLE("a,b" BIGINT, "Q""uote" TEXT)
                LANGUAGE SQL STABLE BEGIN ATOMIC SELECT x, 'old'; END
                """);
            await ExecuteAsync(session, "CREATE FUNCTION read_rows(p INT) RETURNS TABLE(n BIGINT, tag TEXT) " +
                "LANGUAGE SQL STABLE BEGIN ATOMIC SELECT * FROM choose_row(p); END");
            await ExecuteAsync(session, "CREATE VIEW picked AS SELECT * FROM choose_row(3)");
            await ExecuteAsync(session, "CREATE FUNCTION choose_row(x INT) RETURNS TABLE(n INT, tag TEXT) " +
                "LANGUAGE SQL STABLE BEGIN ATOMIC SELECT x, 'new'; END");
        }

        // Act
        await using var reopened = SqlDatabaseEngine.Create("fn-overload", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);

        // Assert
        restored.Catalog.RecordSpaceFormatVersion.ShouldBe(52);
        (await RowsAsync(reader, "SELECT * FROM choose_row(3)")).ShouldBe([[3, "new"]]);
        (await RowsAsync(reader, "SELECT * FROM read_rows(3)")).ShouldBe([[3L, "old"]]);
        (await RowsAsync(reader, """SELECT "a,b", "Q""uote" FROM picked""")).ShouldBe([[3L, "old"]]);
        await RefuseAsync(reader, "DROP FUNCTION choose_row(BIGINT)", "CS03302");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A stored scalar overload retains its expression name alongside the built-in FROM function")]
    public async Task OpenDatabaseAsync_ScalarSeriesOverload_ShouldPreserveOnlyTheScalarPin()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("fn-legacy-name", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, "CREATE FUNCTION generate_series(p INT) RETURNS INT IMMUTABLE RETURN p + 1");
            await ExecuteAsync(session, "CREATE VIEW legacy_call AS SELECT generate_series(n) AS val " +
                "FROM generate_series(1,generate_series(1)) AS g(n)");
            await ExecuteAsync(session, "CREATE FUNCTION series_rows() RETURNS SETOF INT LANGUAGE SQL STABLE " +
                "BEGIN ATOMIC SELECT generate_series(n) FROM generate_series(1,generate_series(1)) AS g(n); END");
        }

        // Act
        await using var reopened = SqlDatabaseEngine.Create("fn-legacy-name", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);

        // Assert
        restored.Catalog.Views.ShouldHaveSingleItem().FunctionCalls.Count.ShouldBe(2);
        (await RowsAsync(reader, "SELECT val FROM legacy_call ORDER BY val")).ShouldBe([[2], [3]]);
        (await RowsAsync(reader, "SELECT * FROM series_rows() ORDER BY 1")).ShouldBe([[2], [3]]);
        await RefuseAsync(reader, "DROP FUNCTION generate_series(INT)", "CS03302");
        await RefuseAsync(reader, "CREATE FUNCTION generate_series() RETURNS SETOF INT " +
            "LANGUAGE SQL BEGIN ATOMIC SELECT 1; END", "CS03301");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Unknown row function arguments take their type from matching signatures")]
    public async Task ExecuteAsync_UnknownLiterals_ShouldPreferTextOnlyAmongMatchingOverloads()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fn-unknown", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE FUNCTION pair(a INT,b INT) RETURNS SETOF INT LANGUAGE SQL BEGIN ATOMIC SELECT a+b; END");
        await ExecuteAsync(session, "CREATE FUNCTION pair(a TEXT,b TEXT) RETURNS SETOF TEXT LANGUAGE SQL BEGIN ATOMIC SELECT a||b; END");
        await ExecuteAsync(session, "CREATE FUNCTION pair(a BIGINT,b TEXT) RETURNS SETOF TEXT LANGUAGE SQL BEGIN ATOMIC SELECT b; END");
        await ExecuteAsync(session, "CREATE FUNCTION flags(p BOOLEAN) RETURNS SETOF BOOLEAN LANGUAGE SQL BEGIN ATOMIC SELECT p; END");

        // Act
        var numbers = await RowsAsync(session, "SELECT * FROM pair(1, '2')");
        var strings = await RowsAsync(session, "SELECT * FROM pair('1', '2')");

        // Assert
        numbers.ShouldBe([[3]]);
        strings.ShouldBe([["12"]]);
        (await RowsAsync(session, "SELECT * FROM flags('yes')")).ShouldBe([[true]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A record replacement must fit its dependent view descriptor")]
    public async Task ExecuteAsync_ChangedRecordBody_ShouldRevalidateDependentDescriptorsBeforePublication()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fn-record", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string define = "CREATE OR REPLACE FUNCTION record_rows() RETURNS SETOF RECORD LANGUAGE SQL BEGIN ATOMIC SELECT ";
        await ExecuteAsync(session, define + "1, 'old'; END");
        await ExecuteAsync(session, "CREATE VIEW typed_rows AS SELECT * FROM record_rows() AS r(n INT, tag TEXT)");
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        await RefuseAsync(session, define + "1; END", "CS01093", "typed_rows");
        await RefuseAsync(session, define + "'bad', 'new'; END", "CS01093", "typed_rows");

        // Assert
        database.Catalog.DdlGeneration.ShouldBe(generation);
        (await RowsAsync(session, "SELECT * FROM typed_rows")).ShouldBe([[1, "old"]]);
        await ExecuteAsync(session, define + "2, 'new'; END");
        (await RowsAsync(session, "SELECT * FROM typed_rows")).ShouldBe([[2, "new"]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Numeric and Boolean TABLE outputs use PostgreSQL assignment conversions")]
    public async Task ExecuteAsync_TableResultAssignments_ShouldRoundBeforeCheckingTheIntegerRange()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fn-assign", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE FUNCTION assigned_rows() RETURNS TABLE(n INT, m BIGINT, flag TEXT, f INT) " +
            "LANGUAGE SQL IMMUTABLE BEGIN ATOMIC SELECT 2.5, -2.5, TRUE, CAST(2.5 AS DOUBLE PRECISION); END");

        // Act
        var rows = await RowsAsync(session, "SELECT * FROM assigned_rows()");

        // Assert
        rows.ShouldBe([[3, -3L, "true", 2]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CREATE FUNCTION validates every projected field even for an empty set")]
    [InlineData("SETOF INT", "SELECT 1,2 WHERE FALSE")]
    [InlineData("TABLE(a INT, b INT)", "SELECT 1 WHERE FALSE")]
    [InlineData("TABLE(a INT, b INT)", "SELECT 1,'bad' WHERE FALSE")]
    [InlineData("TABLE(a INT, a TEXT)", "SELECT 1,'bad'")]
    [InlineData("SETOF INT", "SELECT * FROM bad_rows()")]
    public async Task ExecuteAsync_InvalidSetDeclaration_ShouldLeaveNoFunction(string result, string body)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fn-malformed", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        await RefuseAsync(session, $"CREATE FUNCTION bad_rows() RETURNS {result} LANGUAGE SQL BEGIN ATOMIC {body}; END", "CS03301");

        // Assert
        database.Catalog.Functions.ShouldBeEmpty();
    }
}
